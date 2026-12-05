using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Differential.Abstractions;
using GeneralUpdate.Differential.Formats;

namespace GeneralUpdate.Differential.Differ
{
    /// <summary>
    /// Binary differ built on a block-level FNV-1a hash index for faster candidate matching.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Differences over <see cref="BsdiffDiffer"/> (classic BSDIFF):
    /// - Block hash index replaces suffix array for candidate lookup (O(n) typical vs O(n log n)).
    /// - Configurable memory budget via <see cref="MaxWindowSize"/>.
    /// - Fixed-size block hashing with stride-based sampling for dense coverage.
    /// - Produces BSDIFF-compatible patch format (with integrity footer) readable by any Dirty implementation.
    /// </para>
    /// <para>
    /// Note: this is not the HDiffPatch algorithm despite historical naming — it is a
    /// block-hash matcher emitting standard BSDIFF40 tuples. Files exceeding
    /// <see cref="MaxWindowSize"/> are rejected with a descriptive error; true streaming
    /// (disk-backed old file) is tracked for a later release.
    /// </para>
    /// </remarks>
    public class BlockHashDiffer : IBinaryDiffer
    {
        #region Constants

        private const int MinMatchLength = 16;

        /// <summary>Maximum bytes merged into a single literal run (4MB).</summary>
        private const int LiteralFlushLimit = 4 * 1024 * 1024;

        // FNV-1a parameters
        private const uint FnvPrime32 = 16777619u;
        private const uint FnvOffset32 = 2166136261u;

        #endregion Constants

        #region Configuration

        /// <summary>Block size for hash indexing (default 64KB).</summary>
        public int BlockSize { get; }

        /// <summary>Maximum memory budget for loading the old file (default 128MB).</summary>
        public int MaxWindowSize { get; }

        private readonly ICompressionProvider _compressionProvider;

        /// <summary>
        /// Cached patch applier. Patch application is format detection driven, so the provider here
        /// only affects this differ's own <see cref="Clean"/> output; constructing the delegate once
        /// avoids an allocation (and a second provider instance) per call.
        /// </summary>
        private readonly BsdiffDiffer _patchApplier;

        #endregion Configuration

        #region Constructor

        /// <summary>
        /// Initialises a new streaming differ with Deflate compression by default.
        /// </summary>
        public BlockHashDiffer()
            : this(new DeflateCompressionProvider(), 64 * 1024, 128 * 1024 * 1024)
        {
        }

        /// <summary>
        /// Initialises a new streaming differ with custom compression and parameters.
        /// </summary>
        /// <param name="compressionProvider">Compression strategy for patch data.</param>
        /// <param name="blockSize">Block size for hash indexing (default 64KB).</param>
        /// <param name="maxWindowSize">
        /// Maximum memory budget for loading the old file (default 128MB).
        /// Files exceeding this budget will fall back to full-memory load for correctness.
        /// </param>
        public BlockHashDiffer(ICompressionProvider compressionProvider, int blockSize, int maxWindowSize)
        {
            _compressionProvider = compressionProvider ?? throw new ArgumentNullException(nameof(compressionProvider));
            BlockSize = blockSize > 0 ? blockSize : throw new ArgumentOutOfRangeException(nameof(blockSize));
            MaxWindowSize = maxWindowSize > 0 ? maxWindowSize : throw new ArgumentOutOfRangeException(nameof(maxWindowSize));
            _patchApplier = new BsdiffDiffer(_compressionProvider);
        }

        #endregion Constructor

        #region IBinaryDiffer

        /// <inheritdoc/>
        public Task CleanAsync(string oldFilePath, string newFilePath, string patchFilePath, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.Run(() => Clean(oldFilePath, newFilePath, patchFilePath, ct), ct);
        }

        /// <inheritdoc/>
        public Task DirtyAsync(string oldFilePath, string newFilePath, string patchFilePath, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            // Patch application (including footer verification) is identical to BsdiffDiffer.Dirty;
            // delegate to the cached instance.
            return _patchApplier.DirtyAsync(oldFilePath, newFilePath, patchFilePath, ct);
        }

        #endregion IBinaryDiffer

        #region Clean Implementation

        private void Clean(string oldFilePath, string newFilePath, string patchFilePath, CancellationToken ct)
        {
            ValidatePaths(oldFilePath, newFilePath, patchFilePath);
            ct.ThrowIfCancellationRequested();

            var oldFileInfo = new FileInfo(oldFilePath);
            var newFileInfo = new FileInfo(newFilePath);

            // Load files with memory budget
            byte[] oldBytes;
            if (oldFileInfo.Length <= MaxWindowSize)
                oldBytes = File.ReadAllBytes(oldFilePath);
            else
                oldBytes = ReadFileWithBudget(oldFilePath, MaxWindowSize);

            byte[] newBytes;
            if (newFileInfo.Length <= MaxWindowSize)
                newBytes = File.ReadAllBytes(newFilePath);
            else
                newBytes = ReadFileWithBudget(newFilePath, MaxWindowSize);

            // Hashes are computed while the files are already resident; no extra I/O pass.
            byte[] baseHash = HashUtility.ComputeSha256(oldBytes);
            byte[] targetHash = HashUtility.ComputeSha256(newBytes);

            bool cancelled = false;
            try
            {
                CleanTo(oldBytes, newBytes, baseHash, targetHash, patchFilePath, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                throw;
            }
            finally
            {
                if (cancelled)
                {
                    // A half-written patch is worthless; drop it so no caller mistakes it for output.
                    try { File.Delete(patchFilePath); } catch { /* best-effort cleanup */ }
                }
            }
        }

        private void CleanTo(byte[] oldBytes, byte[] newBytes, byte[] baseHash, byte[] targetHash,
            string patchFilePath, CancellationToken ct)
        {
            using (var output = new FileStream(patchFilePath, FileMode.Create))
            {
                // Write extended header (placeholder values, overwritten at end)
                byte[] header = new byte[BsdiffFormat.ExtendedHeaderSize];
                BsdiffFormat.WriteInt64(BsdiffFormat.FileSignature, header, 0);
                BsdiffFormat.WriteInt64(0, header, 8);   // ctrl length (filled later)
                BsdiffFormat.WriteInt64(0, header, 16);  // diff length (filled later)
                BsdiffFormat.WriteInt64(newBytes.Length, header, 24);
                header[32] = PatchFooter.EncodeHeaderByte(_compressionProvider.FormatVersion);

                long headerStart = output.Position;
                output.Write(header, 0, header.Length);


                // Build block-level hash index from old file
                var blockIndex = BuildBlockIndex(oldBytes, ct);

                // Temporary buffers for diff/extra data
                using (var diffMemory = new MemoryStream())
                using (var extraMemory = new MemoryStream())
                {
                    long ctrlLength;
                    using (var ctrlCompress = _compressionProvider.CreateCompressStream(output, ct))
                    {
                        ctrlLength = ComputeDiff(oldBytes, newBytes, blockIndex, ctrlCompress, diffMemory, extraMemory, ct);
                    }

                    long ctrlEndPos = output.Position;
                    BsdiffFormat.WriteInt64(ctrlEndPos - headerStart - BsdiffFormat.ExtendedHeaderSize, header, 8);

                    // Write compressed diff data. The copies observe the token: a cancelled Clean
                    // must not finish compressing (and then publish) the patch anyway.
                    using (var diffCompress = _compressionProvider.CreateCompressStream(output, ct))
                    {
                        diffMemory.Position = 0;
                        PatchIo.CopyWithCancellation(diffMemory, diffCompress, ct);
                    }

                    long diffEndPos = output.Position;
                    BsdiffFormat.WriteInt64(diffEndPos - ctrlEndPos, header, 16);

                    // Write compressed extra data
                    using (var extraCompress = _compressionProvider.CreateCompressStream(output, ct))
                    {
                        extraMemory.Position = 0;
                        PatchIo.CopyWithCancellation(extraMemory, extraCompress, ct);
                    }

                    // Integrity trailer: base + target SHA256, after the extra block. Announced by
                    // the header's footer flag, so readers of this version require it and older
                    // releases reject the patch instead of mis-applying it.
                    ct.ThrowIfCancellationRequested();
                    PatchFooter.Create(baseHash, targetHash).Write(output);

                    // Seek back and write the final header. This is the last checkpoint before the
                    // patch counts as complete.
                    ct.ThrowIfCancellationRequested();
                    long endPos = output.Position;
                    output.Position = headerStart;
                    output.Write(header, 0, header.Length);
                    output.Position = endPos;
                }
            }
        }

        #endregion Clean Implementation

        #region Core Algorithm

        /// <summary>
        /// Builds a hash index mapping FNV-1a block hashes to positions in the old file.
        /// Stride is BlockSize/4 for denser coverage without excessive memory.
        /// </summary>
        private Dictionary<uint, List<int>> BuildBlockIndex(byte[] oldBytes, CancellationToken ct)
        {
            int stride = Math.Max(1, BlockSize / 4);
            var index = new Dictionary<uint, List<int>>((oldBytes.Length / stride) + 1);
            int cancellationBudget = 0;

            for (int pos = 0; pos <= oldBytes.Length - MinMatchLength; pos += stride)
            {
                if (++cancellationBudget >= 1024)
                {
                    ct.ThrowIfCancellationRequested();
                    cancellationBudget = 0;
                }

                uint hash = ComputeBlockHash(oldBytes, pos, Math.Min(BlockSize, oldBytes.Length - pos));

                if (!index.TryGetValue(hash, out var positions))
                {
                    positions = new List<int>(2);
                    index[hash] = positions;
                }
                positions.Add(pos);
            }

            return index;
        }

        /// <summary>
        /// Computes an FNV-1a hash over a block of bytes.
        /// </summary>
        private static uint ComputeBlockHash(byte[] data, int offset, int length)
        {
            uint hash = FnvOffset32;
            int end = offset + length;
            for (int i = offset; i < end; i++)
            {
                hash ^= data[i];
                hash *= FnvPrime32;
            }
            return hash;
        }

        /// <summary>
        /// Core diff computation. Iterates through the new file, finds matches in the old file
        /// using block hash lookups with byte-level extension, and writes BSDIFF-compatible
        /// control/diff/extra tuples.
        /// </summary>
        /// <returns>Number of bytes written to ctrlStream.</returns>
        private long ComputeDiff(
            byte[] oldBytes,
            byte[] newBytes,
            Dictionary<uint, List<int>> blockIndex,
            Stream ctrlStream,
            Stream diffStream,
            Stream extraStream,
            CancellationToken ct)
        {
            long ctrlBytes = 0;
            int newPos = 0;
            int lastOldPos = 0; // Mirror of the applier's old-file position (diff base chain)
            int lastEmitted = 0; // Tracks last emitted new-file position to avoid double-writing
                                   // when a backwards-extending match overlaps previously emitted no-match chunks.
            int cancellationBudget = 0;

            // Reusable write buffer
            byte[] buf = new byte[8];
            byte[] writeBuf = new byte[64 * 1024]; // 64KB buffered write buffer

            while (newPos < newBytes.Length)
            {
                if (++cancellationBudget >= 256)
                {
                    ct.ThrowIfCancellationRequested();
                    cancellationBudget = 0;
                }

                // Try to find a match in old file starting at newPos
                int matchLen = 0;
                int matchOldPos = 0;

                int blockLen = Math.Min(BlockSize, newBytes.Length - newPos);
                uint hash = ComputeBlockHash(newBytes, newPos, blockLen);

                if (blockIndex.TryGetValue(hash, out var candidates))
                {
                    foreach (int oldPos in candidates)
                    {
                        int len = MeasureForwardMatch(oldBytes, newBytes, oldPos, newPos);
                        if (len > matchLen)
                        {
                            matchLen = len;
                            matchOldPos = oldPos;
                            if (matchLen >= BlockSize) break;
                        }
                    }
                }

                if (matchLen >= MinMatchLength)
                {
                    // Find how far back the match extends from newPos
                    int backwardLen = 0;
                    while (backwardLen < newPos && backwardLen < matchOldPos &&
                           oldBytes[matchOldPos - backwardLen - 1] == newBytes[newPos - backwardLen - 1])
                    {
                        backwardLen++;
                    }

                    // The region [newPos - backwardLen, newPos) is the diff region
                    int diffStart = newPos - backwardLen;

                    // Clamp backward region: previously emitted bytes [lastEmitted, newPos) —
                    // including any deferred literal run — must not be written twice.
                    if (diffStart < lastEmitted)
                    {
                        int overlap = lastEmitted - diffStart;
                        backwardLen -= overlap;
                        diffStart = lastEmitted;
                    }

                    // Flush a deferred literal run before the diff tuple: the run's bytes end at
                    // diffStart because backward extension consumed into it.
                    if (diffStart > lastEmitted)
                    {
                        int literalLen = diffStart - lastEmitted;
                        BsdiffFormat.WriteInt64(0, buf, 0);
                        ctrlStream.Write(buf, 0, 8);
                        BsdiffFormat.WriteInt64(literalLen, buf, 0);
                        ctrlStream.Write(buf, 0, 8);
                        BsdiffFormat.WriteInt64(0, buf, 0);
                        ctrlStream.Write(buf, 0, 8);
                        WriteBufferedRaw(newBytes, lastEmitted, literalLen, extraStream, writeBuf);
                        ctrlBytes += 24;
                        lastEmitted = diffStart;
                    }

                    if (diffStart < newPos)
                    {
                        // Forward diff: find optimal diff within the forward region
                        int s = 0, sf = 0, lenf = 0;
                        int diffMid = newPos;
                        int diffOldRef = matchOldPos - backwardLen;

                        for (int i = 0; diffStart + i < diffMid && diffOldRef + i < oldBytes.Length; i++)
                        {
                            if (oldBytes[diffOldRef + i] == newBytes[diffStart + i])
                                s++;
                            if (s * 2 - i > sf * 2 - lenf)
                            {
                                sf = s;
                                lenf = i + 1;
                            }
                        }

                        // Write diff bytes (lenf bytes)
                        WriteBuffered(newBytes, diffStart, lenf, oldBytes, diffOldRef, diffStream, writeBuf);

                        // Extra region: bytes between [diffStart + lenf, newPos) plus the match itself
                        int extraStart = diffStart + lenf;
                        int extraLen = (newPos - extraStart) + matchLen;

                        // Write extra bytes
                        WriteBufferedRaw(newBytes, extraStart, extraLen, extraStream, writeBuf);

                        // Control tuple: (diff_len, extra_len, old_seek). Upstream BSDIFF
                        // semantics: seek is applied before this tuple's diff read, i.e. it is
                        // the offset from the applier's current old position (the lastOldPos
                        // mirror) to this tuple's diff base.
                        long seek = (matchOldPos - backwardLen) - lastOldPos;
                        BsdiffFormat.WriteInt64(lenf, buf, 0);
                        ctrlStream.Write(buf, 0, 8);
                        BsdiffFormat.WriteInt64(extraLen, buf, 0);
                        ctrlStream.Write(buf, 0, 8);
                        BsdiffFormat.WriteInt64(seek, buf, 0);
                        ctrlStream.Write(buf, 0, 8);

                        ctrlBytes += 24;

                        // Mirror advances past this tuple's diff read (extra never reads old).
                        lastOldPos = (matchOldPos - backwardLen) + lenf;
                        newPos = extraStart + extraLen;
                        lastEmitted = newPos;
                    }
                    else
                    {
                        // Match found but all backward bytes already emitted. Emit the match as
                        // pure extra data: the extra block is copied verbatim, the old stream is
                        // never consulted, so seek stays 0 and lastOldPos must NOT advance
                        // (a phantom advance here desynchronises the seek chain of every tuple
                        // that follows — the apply side only ever adds Z to its old position).
                        int extraLen = matchLen;
                        BsdiffFormat.WriteInt64(0, buf, 0);
                        ctrlStream.Write(buf, 0, 8);
                        BsdiffFormat.WriteInt64(extraLen, buf, 0);
                        ctrlStream.Write(buf, 0, 8);
                        BsdiffFormat.WriteInt64(0, buf, 0);
                        ctrlStream.Write(buf, 0, 8);
                        WriteBufferedRaw(newBytes, newPos, extraLen, extraStream, writeBuf);
                        ctrlBytes += 24;
                        newPos += extraLen;
                        lastEmitted = newPos;
                    }
                }
                else
                {
                    // No good match found. Defer emission: advance the scan window without
                    // writing a tuple, so consecutive no-match regions coalesce into one
                    // literal tuple (one 24-byte control record per run instead of per 64
                    // bytes, which used to inflate incompressible regions by ~37.5%). The
                    // hash-lookup positions are unchanged, so match behaviour is identical.
                    int step = Math.Min(64, newBytes.Length - newPos);
                    newPos += step;

                    // Hard cap on a single literal run keeps control fields comfortably within
                    // int range for the apply side.
                    if (newPos - lastEmitted >= LiteralFlushLimit)
                    {
                        int literalLen = newPos - lastEmitted;
                        BsdiffFormat.WriteInt64(0, buf, 0);
                        ctrlStream.Write(buf, 0, 8);
                        BsdiffFormat.WriteInt64(literalLen, buf, 0);
                        ctrlStream.Write(buf, 0, 8);
                        BsdiffFormat.WriteInt64(0, buf, 0);
                        ctrlStream.Write(buf, 0, 8);
                        WriteBufferedRaw(newBytes, lastEmitted, literalLen, extraStream, writeBuf);
                        ctrlBytes += 24;
                        lastEmitted = newPos;
                    }
                }
            }

            // Flush the trailing deferred literal run before the terminal record.
            if (lastEmitted < newPos)
            {
                int literalLen = newPos - lastEmitted;
                BsdiffFormat.WriteInt64(0, buf, 0);
                ctrlStream.Write(buf, 0, 8);
                BsdiffFormat.WriteInt64(literalLen, buf, 0);
                ctrlStream.Write(buf, 0, 8);
                BsdiffFormat.WriteInt64(0, buf, 0);
                ctrlStream.Write(buf, 0, 8);
                WriteBufferedRaw(newBytes, lastEmitted, literalLen, extraStream, writeBuf);
                ctrlBytes += 24;
                lastEmitted = newPos;
            }

            // Terminal control record (all zeros)
            byte[] termBuf = new byte[24];
            ctrlStream.Write(termBuf, 0, 24);
            ctrlBytes += 24;

            return ctrlBytes;
        }

        /// <summary>
        /// Measures how many bytes match forward from the candidate positions.
        /// Does NOT extend backward -- that is handled separately in ComputeDiff.
        /// </summary>
        private static int MeasureForwardMatch(byte[] oldBytes, byte[] newBytes, int oldPos, int newPos)
        {
            int maxLen = Math.Min(oldBytes.Length - oldPos, newBytes.Length - newPos);
            int len = 0;
            while (len < maxLen && oldBytes[oldPos + len] == newBytes[newPos + len])
                len++;
            return len;
        }

        /// <summary>
        /// Writes diff bytes: newData[start+i] - oldData[oldStart+i] for i in [0, count).
        /// Uses buffered writes for performance.
        /// </summary>
        private static void WriteBuffered(byte[] newData, int start, int count,
            byte[] oldData, int oldStart, Stream output, byte[] buffer)
        {
            int bufPos = 0;
            for (int i = 0; i < count; i++)
            {
                buffer[bufPos++] = (byte)(newData[start + i] - oldData[oldStart + i]);
                if (bufPos >= buffer.Length)
                {
                    output.Write(buffer, 0, bufPos);
                    bufPos = 0;
                }
            }
            if (bufPos > 0)
                output.Write(buffer, 0, bufPos);
        }

        /// <summary>
        /// Writes raw bytes from data[start..start+count) to the output stream using buffered writes.
        /// </summary>
        private static void WriteBufferedRaw(byte[] data, int start, int count, Stream output, byte[] buffer)
        {
            int remaining = count;
            int pos = start;
            while (remaining > 0)
            {
                int chunk = Math.Min(remaining, buffer.Length);
                Buffer.BlockCopy(data, pos, buffer, 0, chunk);
                output.Write(buffer, 0, chunk);
                pos += chunk;
                remaining -= chunk;
            }
        }

        #endregion Core Algorithm

        #region Helpers

        private static void ValidatePaths(string oldPath, string newPath, string patchPath)
        {
            if (string.IsNullOrWhiteSpace(oldPath)) throw new ArgumentNullException(nameof(oldPath));
            if (string.IsNullOrWhiteSpace(newPath)) throw new ArgumentNullException(nameof(newPath));
            if (string.IsNullOrWhiteSpace(patchPath)) throw new ArgumentNullException(nameof(patchPath));
        }

        /// <summary>
        /// Reads up to <paramref name="maxBytes"/> from the file at <paramref name="path"/>.
        /// Throws <see cref="InvalidOperationException"/> when the file is larger than <paramref name="maxBytes"/>
        /// so callers never silently operate on truncated data.
        /// </summary>
        private static byte[] ReadFileWithBudget(string path, int maxBytes)
        {
            var fileLength = new FileInfo(path).Length;
            if (fileLength > maxBytes)
                throw new InvalidOperationException(
                    $"File '{path}' is {fileLength} bytes, which exceeds the maximum window size of {maxBytes} bytes. " +
                    $"Increase MaxWindowSize or reduce the file size.");

            byte[] buffer = new byte[maxBytes];
            int totalRead = 0;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                while (totalRead < maxBytes)
                {
                    int read = fs.Read(buffer, totalRead, maxBytes - totalRead);
                    if (read == 0) break;
                    totalRead += read;
                }
            }
            // Trim buffer to actual bytes read.
            if (totalRead < maxBytes)
                Array.Resize(ref buffer, totalRead);
            return buffer;
        }

        #endregion Helpers
    }
}
