using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Differential.Abstractions;
using GeneralUpdate.Differential.Formats;

namespace GeneralUpdate.Differential.Differ
{
    /// <summary>
    /// BSDIFF 4.0 file binary differential algorithm.
    /// Implements <see cref="IBinaryDiffer"/> for pluggable architecture compatibility.
    /// </summary>
    /// <remarks>
    /// Supports pluggable compression via <see cref="ICompressionProvider"/>.
    /// Default: <see cref="BZip2CompressionProvider"/> (backward compatible).
    /// Use <see cref="DeflateCompressionProvider"/> (0x01) for faster decompression.
    ///
    /// <para>
    /// Every patch written by <see cref="Clean"/> carries an integrity trailer (see
    /// <see cref="Formats.PatchFooter"/>) holding the SHA256 of the base file and of the produced
    /// file. <see cref="Dirty"/> verifies the local base file before applying and the produced file
    /// afterwards; a mismatch raises <see cref="PatchBaseMismatchException"/> /
    /// <see cref="PatchVerificationException"/> and never touches the original file. Footer-less
    /// (legacy) patches are applied without verification, preserving historical behaviour.
    /// </para>
    ///
    /// <para>
    /// Thread-safety: this class is safe for concurrent calls provided the configured
    /// <see cref="ICompressionProvider"/> is thread-safe. The built-in providers
    /// (<see cref="BZip2CompressionProvider"/>, <see cref="DeflateCompressionProvider"/>,
    /// <see cref="BrotliCompressionProvider"/>) are all safe for concurrent use.
    /// </para>
    /// </remarks>
    public class BsdiffDiffer : IBinaryDiffer
    {
        #region Private Members

        private const int BufferSize = 1048576;

        private readonly ICompressionProvider _compressionProvider;

        #endregion Private Members

        #region Constructors

        /// <summary>
        /// Initialises a new BsdiffDiffer with BZip2 compression (backward compatible).
        /// </summary>
        public BsdiffDiffer()
            : this(new BZip2CompressionProvider())
        {
        }

        /// <summary>
        /// Initialises a new BsdiffDiffer with the specified compression provider.
        /// </summary>
        /// <param name="compressionProvider">The compression strategy to use for patch data.</param>
        public BsdiffDiffer(ICompressionProvider compressionProvider)
        {
            _compressionProvider = compressionProvider ?? throw new ArgumentNullException(nameof(compressionProvider));
        }

        #endregion Constructors

        #region IBinaryDiffer Implementation

        /// <inheritdoc/>
        public Task CleanAsync(string oldFilePath, string newFilePath, string patchFilePath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.Run(() => Clean(oldFilePath, newFilePath, patchFilePath, cancellationToken), cancellationToken);
        }

        /// <inheritdoc/>
        public Task DirtyAsync(string oldFilePath, string newFilePath, string patchFilePath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.Run(() => Dirty(oldFilePath, newFilePath, patchFilePath, cancellationToken), cancellationToken);
        }

        #endregion IBinaryDiffer Implementation

        #region Public Methods

        /// <summary>
        /// Generates a BSDIFF patch from oldfilePath to patchPath, with an integrity footer.
        /// </summary>
        public async Task Clean(string oldfilePath, string newfilePath, string patchPath,
            CancellationToken cancellationToken = default)
        {
            await Task.Run(() =>
            {
                ValidationParameters(oldfilePath, newfilePath, patchPath);
                cancellationToken.ThrowIfCancellationRequested();

                byte[] oldBytes = File.ReadAllBytes(oldfilePath);
                byte[] newBytes = File.ReadAllBytes(newfilePath);

                // Hashes are computed while the files are already resident; no extra I/O pass.
                byte[] baseHash = HashUtility.ComputeSha256(oldBytes);
                byte[] targetHash = HashUtility.ComputeSha256(newBytes);

                bool cancelled = false;
                try
                {
                    CleanTo(oldBytes, newBytes, baseHash, targetHash, patchPath, cancellationToken);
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
                        try { File.Delete(patchPath); } catch { /* best-effort cleanup */ }
                    }
                }
            });
        }

        private void CleanTo(byte[] oldBytes, byte[] newBytes, byte[] baseHash, byte[] targetHash,
            string patchPath, CancellationToken cancellationToken)
        {
            using (var output = new FileStream(patchPath, FileMode.Create))
            {
                    // Header layout:
                    //   0    8   "BSDIFF40" (magic)
                    //   8    8   length of compressed ctrl block
                    //  16    8   length of compressed diff block
                    //  24    8   length of new file
                    //  32    1   compression format with the footer flag set (0x80|format:
                    //            0x00=BZip2, 0x01=Deflate, 0x02=Brotli, 0x03=LZMA)
                    byte[] header = new byte[BsdiffFormat.ExtendedHeaderSize];
                    BsdiffFormat.WriteInt64(BsdiffFormat.FileSignature, header, 0);
                    BsdiffFormat.WriteInt64(0, header, 8);
                    BsdiffFormat.WriteInt64(0, header, 16);
                    BsdiffFormat.WriteInt64(newBytes.Length, header, 24);
                    header[32] = PatchFooter.EncodeHeaderByte(_compressionProvider.FormatVersion);

                    long startPosition = output.Position;
                    output.Write(header, 0, header.Length);

                    int[] I = SuffixSort(oldBytes, cancellationToken);

                    // Diff/extra accumulators each grow to the new file size. Small and medium
                    // files accumulate in preallocated heap buffers (same peak as the original
                    // implementation, zero disk I/O); files beyond ScratchMemoryThreshold fall
                    // back to delete-on-close scratch files so generation peak stays bounded no
                    // matter how large the input.
                    using (Stream dbScratch = CreateAccumulator(newBytes.Length))
                    using (Stream ebScratch = CreateAccumulator(newBytes.Length))
                    {
                    using (var compressStream = _compressionProvider.CreateCompressStream(output, cancellationToken))
                    {
                        // Compute the differences, writing ctrl as we go
                        int cancellationBudget = 0;
                        int scan = 0;
                        int pos = 0;
                        int len = 0;
                        int lastscan = 0;
                        int lastpos = 0;
                        int lastoffset = 0;
                        // Mirror of the applier's old-file position: the old offset the
                        // applier is parked at when this tuple begins.
                        int oldPosMirror = 0;
                        while (scan < newBytes.Length)
                        {
                            // Periodic cancellation checkpoint (kept coarse to stay off the hot path).
                            if (++cancellationBudget >= 256)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                cancellationBudget = 0;
                            }

                            int oldscore = 0;

                            for (int scsc = scan += len; scan < newBytes.Length; scan++)
                            {
                                len = Search(I, oldBytes, newBytes, scan, 0, oldBytes.Length, out pos);

                                for (; scsc < scan + len; scsc++)
                                {
                                    if ((scsc + lastoffset < oldBytes.Length) &&
                                        (oldBytes[scsc + lastoffset] == newBytes[scsc]))
                                        oldscore++;
                                }

                                if ((len == oldscore && len != 0) || (len > oldscore + 8))
                                    break;

                                if ((scan + lastoffset < oldBytes.Length) &&
                                    (oldBytes[scan + lastoffset] == newBytes[scan]))
                                    oldscore--;
                            }

                            if (len != oldscore || scan == newBytes.Length)
                            {
                                int s = 0;
                                int sf = 0;
                                int lenf = 0;
                                for (int i = 0; (lastscan + i < scan) && (lastpos + i < oldBytes.Length);)
                                {
                                    if (oldBytes[lastpos + i] == newBytes[lastscan + i])
                                        s++;
                                    i++;
                                    if (s * 2 - i > sf * 2 - lenf)
                                    {
                                        sf = s;
                                        lenf = i;
                                    }
                                }

                                int lenb = 0;
                                if (scan < newBytes.Length)
                                {
                                    s = 0;
                                    int sb = 0;
                                    for (int i = 1; (scan >= lastscan + i) && (pos >= i); i++)
                                    {
                                        if (oldBytes[pos - i] == newBytes[scan - i])
                                            s++;
                                        if (s * 2 - i > sb * 2 - lenb)
                                        {
                                            sb = s;
                                            lenb = i;
                                        }
                                    }
                                }

                                if (lastscan + lenf > scan - lenb)
                                {
                                    int overlap = (lastscan + lenf) - (scan - lenb);
                                    s = 0;
                                    int ss = 0;
                                    int lens = 0;
                                    for (int i = 0; i < overlap; i++)
                                    {
                                        if (newBytes[lastscan + lenf - overlap + i] ==
                                            oldBytes[lastpos + lenf - overlap + i])
                                            s++;
                                        if (newBytes[scan - lenb + i] == oldBytes[pos - lenb + i])
                                            s--;
                                        if (s > ss)
                                        {
                                            ss = s;
                                            lens = i + 1;
                                        }
                                    }

                                    lenf += lens - overlap;
                                    lenb -= lens;
                                }

                                for (int i = 0; i < lenf; i++)
                                    dbScratch.WriteByte((byte)(newBytes[lastscan + i] - oldBytes[lastpos + i]));
                                for (int i = 0; i < (scan - lenb) - (lastscan + lenf); i++)
                                    ebScratch.WriteByte(newBytes[lastscan + lenf + i]);

                                byte[] buf = new byte[8];
                                BsdiffFormat.WriteInt64(lenf, buf, 0);
                                compressStream.Write(buf, 0, 8);

                                BsdiffFormat.WriteInt64((scan - lenb) - (lastscan + lenf), buf, 0);
                                compressStream.Write(buf, 0, 8);

                                // Upstream BSDIFF semantics: ctrl[2] is applied BEFORE this
                                // tuple's diff read, so it is the offset from the old position the
                                // applier holds (oldPosMirror) to this tuple's diff base
                                // (lastpos). The mirror then advances past our diff read.
                                BsdiffFormat.WriteInt64(lastpos - oldPosMirror, buf, 0);
                                compressStream.Write(buf, 0, 8);
                                oldPosMirror = lastpos + lenf;

                                lastscan = scan - lenb;
                                lastpos = pos - lenb;
                                lastoffset = pos - scan;
                            }
                        }
                    }

                    // Compute size of compressed ctrl data
                    long controlEndPosition = output.Position;
                    BsdiffFormat.WriteInt64(controlEndPosition - startPosition - BsdiffFormat.ExtendedHeaderSize, header, 8);

                    // Write compressed diff data
                    using (var compressStream = _compressionProvider.CreateCompressStream(output, cancellationToken))
                    {
                        dbScratch.Position = 0;
                        PatchIo.CopyWithCancellation(dbScratch, compressStream, cancellationToken);
                    }

                    // Compute size of compressed diff data
                    long diffEndPosition = output.Position;
                    BsdiffFormat.WriteInt64(diffEndPosition - controlEndPosition, header, 16);

                    // Write compressed extra data
                    using (var compressStream = _compressionProvider.CreateCompressStream(output, cancellationToken))
                    {
                        ebScratch.Position = 0;
                        PatchIo.CopyWithCancellation(ebScratch, compressStream, cancellationToken);
                    }

                    // Integrity trailer: base + target SHA256. Announced by the header's footer flag,
                    // so readers of this version require it and older releases reject the patch
                    // instead of mis-applying it.
                    cancellationToken.ThrowIfCancellationRequested();
                    PatchFooter.Create(baseHash, targetHash).Write(output);
                    }

                    // Seek to the beginning, write the header, then seek back to end
                    cancellationToken.ThrowIfCancellationRequested();
                    long endPosition = output.Position;
                    output.Position = startPosition;
                    output.Write(header, 0, header.Length);
                    output.Position = endPosition;
                }
        }

        /// <summary>
        /// Applies a BSDIFF patch to produce the new file.
        /// Supports patches written by this version (integrity footer, verified) and the footer-less
        /// formats of earlier releases and of upstream BSDIFF (applied without verification, with
        /// their historical seek timing). I/O is asynchronous; the cancellation token is observed
        /// between chunks, on every exact read and while hashing.
        /// </summary>
        /// <exception cref="PatchFormatException">
        /// Thrown when the patch is truncated, structurally corrupt, uses an unsupported compression
        /// format, or cannot be decoded. The partially written output file is deleted.
        /// </exception>
        /// <exception cref="PatchBaseMismatchException">Thrown when the local base file does not match the patch's recorded base hash.</exception>
        /// <exception cref="PatchVerificationException">Thrown when the produced file does not match the patch's recorded target hash (the output file is deleted).</exception>
        /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled (the partially written output file is deleted).</exception>
        public async Task Dirty(string oldfilePath, string newfilePath, string patchPath, CancellationToken cancellationToken = default)
        {
            ValidationParameters(oldfilePath, newfilePath, patchPath);
            cancellationToken.ThrowIfCancellationRequested();

            PatchFormatInfo formatInfo;
            using (var probeStream = OpenPatchStream(patchPath))
            {
                formatInfo = PatchFormatDetector.Read(probeStream);
            }

            // Verify the local base file against the patch's recorded base hash before any
            // byte of the output is written. A mismatch means the patch would silently
            // corrupt the target file.
            if (formatInfo.Footer != null)
                await VerifyBaseFileAsync(oldfilePath, formatInfo.Footer, cancellationToken).ConfigureAwait(false);

            ICompressionProvider decompressionProvider =
                PatchFormatDetector.ResolveProvider(formatInfo.CompressionFormat);

            try
            {
                await WritePatchedFileAsync(oldfilePath, newfilePath, patchPath, formatInfo, decompressionProvider,
                    cancellationToken).ConfigureAwait(false);

                // Verify the produced file against the patch's recorded target hash. On mismatch
                // the output is removed so no caller can mistake a corrupt file for a success.
                if (formatInfo.Footer != null)
                    await VerifyOutputFileAsync(newfilePath, formatInfo.Footer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancelled: the output is incomplete or unverified by definition.
                PatchIo.TryDeleteFile(newfilePath);
                throw;
            }
            catch (Exception ex) when (PatchIo.IsPatchContentFailure(ex))
            {
                // Decoders report damage in their own exception types, none of which is a
                // PatchException; without this translation a caller that recovers from patch
                // failures (the full-file fallback) is never reached for a corrupt download.
                PatchIo.TryDeleteFile(newfilePath);
                throw new PatchFormatException(
                    $"Corrupt patch '{patchPath}': it is truncated or its data cannot be decoded " +
                    $"({ex.GetType().Name}: {ex.Message}).", ex);
            }

            // Atomic replacement (if needed) is handled by the caller
            // (e.g. DefaultDirtyStrategy.ApplyPatch).
        }

        /// <summary>Decompresses the three patch blocks and writes the patched file to <paramref name="newfilePath"/>.</summary>
        private static async Task WritePatchedFileAsync(
            string oldfilePath,
            string newfilePath,
            string patchPath,
            PatchFormatInfo formatInfo,
            ICompressionProvider decompressionProvider,
            CancellationToken cancellationToken)
        {
            using (var input = new FileStream(oldfilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(newfilePath, FileMode.Create))
            {
                long controlLength = formatInfo.ControlLength;
                long diffLength = formatInfo.DiffLength;
                long newSize = formatInfo.NewSize;
                int actualHeaderSize = formatInfo.HeaderSize;

                byte[] newData = new byte[BufferSize];
                byte[] oldData = new byte[BufferSize];

                // Read three parts of the patch in parallel
                using (var compressedControlStream = OpenPatchStream(patchPath))
                using (var compressedDiffStream = OpenPatchStream(patchPath))
                using (var compressedExtraStream = OpenPatchStream(patchPath))
                {
                    // Seek to the start of each part (using the correct header size)
                    compressedControlStream.Seek(actualHeaderSize, SeekOrigin.Current);
                    compressedDiffStream.Seek(actualHeaderSize + controlLength, SeekOrigin.Current);
                    compressedExtraStream.Seek(actualHeaderSize + controlLength + diffLength, SeekOrigin.Current);

                    // Decompress each part
                    using (var controlStream = decompressionProvider.CreateDecompressStream(compressedControlStream, cancellationToken))
                    using (var diffStream = decompressionProvider.CreateDecompressStream(compressedDiffStream, cancellationToken))
                    using (var extraStream = decompressionProvider.CreateDecompressStream(compressedExtraStream, cancellationToken))
                    {
                        long[] control = new long[3];
                        byte[] buffer = new byte[8];

                        int oldPosition = 0;
                        int newPosition = 0;

                        // The seek convention is fixed by the header, never guessed. Patches of
                        // this version apply ctrl[2] before this tuple's diff read: it jumps from
                        // the previous tuple's diff end to this tuple's diff base. Footer-less
                        // patches come from generators that expressed ctrl[2] relative to the
                        // position AFTER this tuple's diff read, so for those it is applied at the
                        // end of the tuple, exactly like every earlier reader did.
                        bool seekBeforeRead = formatInfo.SeekBeforeRead;

                        while (newPosition < newSize)
                        {
                            // Cancellation checkpoint per control tuple: chunk granularity without
                            // measurable hot-path overhead.
                            cancellationToken.ThrowIfCancellationRequested();

                            // Read control data
                            for (int i = 0; i < 3; i++)
                            {
                                await BsdiffFormat.ReadExactlyAsync(controlStream, buffer, 0, 8, cancellationToken).ConfigureAwait(false);
                                control[i] = BsdiffFormat.ReadInt64(buffer, 0);
                            }

                            // Sanity-check
                            if (newPosition + control[0] > newSize)
                                throw new PatchFormatException("Corrupt patch: diff data exceeds new file size.");
                            if (control[0] > int.MaxValue)
                                throw new PatchFormatException(
                                    $"Corrupt patch: diff block length {control[0]} exceeds maximum supported size ({int.MaxValue}).");

                            if (seekBeforeRead)
                            {
                                // ctrl[2] jumps from the previous tuple's diff end to this tuple's diff base.
                                var seekAhead = oldPosition + control[2];
                                if (seekAhead > int.MaxValue || seekAhead < 0)
                                    throw new PatchFormatException(
                                        $"Corrupt patch: seek offset overflows int: {seekAhead}.");
                                oldPosition = (int)seekAhead;
                            }

                            // Seek old file to the position that the new data is diffed against
                            input.Position = oldPosition;

                            int bytesToCopy = (int)control[0];
                            while (bytesToCopy > 0)
                            {
                                int actualBytesToCopy = Math.Min(bytesToCopy, BufferSize);

                                // Read diff string
                                await BsdiffFormat.ReadExactlyAsync(diffStream, newData, 0, actualBytesToCopy, cancellationToken).ConfigureAwait(false);

                                // Add old data to diff string
                                var remainingInput = input.Length - input.Position;
                                int availableInputBytes = Math.Min(actualBytesToCopy,
                                    remainingInput > int.MaxValue ? int.MaxValue : (int)remainingInput);
                                await BsdiffFormat.ReadExactlyAsync(input, oldData, 0, availableInputBytes, cancellationToken).ConfigureAwait(false);

                                for (int index = 0; index < availableInputBytes; index++)
                                    newData[index] += oldData[index];

                                await output.WriteAsync(newData, 0, actualBytesToCopy, cancellationToken).ConfigureAwait(false);

                                // Adjust counters
                                newPosition += actualBytesToCopy;
                                oldPosition += actualBytesToCopy;
                                bytesToCopy -= actualBytesToCopy;
                            }

                            // Sanity-check
                            if (newPosition + control[1] > newSize)
                                throw new PatchFormatException("Corrupt patch: extra data exceeds new file size.");
                            if (control[1] > int.MaxValue)
                                throw new PatchFormatException(
                                    $"Corrupt patch: extra block length {control[1]} exceeds maximum supported size ({int.MaxValue}).");

                            // Read extra string
                            bytesToCopy = (int)control[1];
                            while (bytesToCopy > 0)
                            {
                                int actualBytesToCopy = Math.Min(bytesToCopy, BufferSize);

                                await BsdiffFormat.ReadExactlyAsync(extraStream, newData, 0, actualBytesToCopy, cancellationToken).ConfigureAwait(false);
                                await output.WriteAsync(newData, 0, actualBytesToCopy, cancellationToken).ConfigureAwait(false);

                                newPosition += actualBytesToCopy;
                                bytesToCopy -= actualBytesToCopy;
                            }

                            if (!seekBeforeRead)
                            {
                                // Historical convention: ctrl[2] jumps relative to this tuple's diff end.
                                var seekAfter = oldPosition + control[2];
                                if (seekAfter > int.MaxValue || seekAfter < 0)
                                    throw new PatchFormatException(
                                        $"Corrupt patch: seek offset overflows int: {seekAfter}.");
                                oldPosition = (int)seekAfter;
                            }
                        }
                    }
                }
            }
        }

        #endregion Public Methods

        #region Private Methods

        private static async Task VerifyBaseFileAsync(string oldfilePath, PatchFooter footer, CancellationToken cancellationToken)
        {
            byte[] actualHash = await HashUtility.ComputeFileSha256Async(oldfilePath, cancellationToken).ConfigureAwait(false);
            if (!BytesEqual(footer.BaseHash, actualHash))
                throw new PatchBaseMismatchException(
                    $"Patch base mismatch: '{oldfilePath}' does not match the base file this patch was generated against. " +
                    "Falling back to a full-file download is required; applying the patch would corrupt the file.",
                    HashUtility.ToHex(footer.BaseHash),
                    HashUtility.ToHex(actualHash));
        }

        private static async Task VerifyOutputFileAsync(string newfilePath, PatchFooter footer, CancellationToken cancellationToken)
        {
            byte[] actualHash = await HashUtility.ComputeFileSha256Async(newfilePath, cancellationToken).ConfigureAwait(false);
            if (!BytesEqual(footer.TargetHash, actualHash))
            {
                // Remove the corrupt output so no caller can mistake it for a success.
                PatchIo.TryDeleteFile(newfilePath);
                throw new PatchVerificationException(
                    $"Patch verification failed: '{newfilePath}' produced by the patch does not match the recorded target hash. " +
                    "The produced file has been deleted; the original file is untouched.",
                    HashUtility.ToHex(footer.TargetHash),
                    HashUtility.ToHex(actualHash));
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i]) return false;
            }
            return true;
        }

        private static FileStream OpenPatchStream(string patchPath)
        {
            return new FileStream(patchPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        /// <summary>
        /// Accumulator memory/disk threshold: below it the diff/extra blocks live in the heap
        /// (fast path, same as the original implementation); above it they spill to scratch files
        /// to keep the generation-time peak bounded.
        /// </summary>
        private const int ScratchMemoryThreshold = 64 * 1024 * 1024;

        /// <summary>
        /// Creates the diff/extra accumulator: a heap stream sized exactly to the new file for
        /// typical inputs, or a delete-on-close scratch file for oversized ones.
        /// </summary>
        private static Stream CreateAccumulator(int newFileSize)
        {
            if (newFileSize <= ScratchMemoryThreshold)
                return new MemoryStream(newFileSize);

            var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            return new BufferedStream(
                new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                    4096, FileOptions.DeleteOnClose | FileOptions.SequentialScan),
                1 << 16);
        }

        private static void ValidationParameters(string oldfilePath, string newfilePath, string patchPath)
        {
            if (string.IsNullOrWhiteSpace(oldfilePath))
                throw new ArgumentNullException(nameof(oldfilePath), "Old file path must not be empty.");
            if (string.IsNullOrWhiteSpace(newfilePath))
                throw new ArgumentNullException(nameof(newfilePath), "New file path must not be empty.");
            if (string.IsNullOrWhiteSpace(patchPath))
                throw new ArgumentNullException(nameof(patchPath), "Patch path must not be empty.");
        }

        private static int CompareBytes(byte[] left, int leftOffset, byte[] right, int rightOffset)
        {
            for (int index = 0; index < left.Length - leftOffset && index < right.Length - rightOffset; index++)
            {
                int diff = left[index + leftOffset] - right[index + rightOffset];
                if (diff != 0) return diff;
            }
            return 0;
        }

        private static int MatchLength(byte[] oldData, int oldOffset, byte[] newData, int newOffset)
        {
            int i;
            for (i = 0; i < oldData.Length - oldOffset && i < newData.Length - newOffset; i++)
            {
                if (oldData[i + oldOffset] != newData[i + newOffset]) break;
            }
            return i;
        }

        private static int Search(int[] I, byte[] oldData, byte[] newData, int newOffset, int start, int end, out int pos)
        {
            if (end - start < 2)
            {
                // Guard against sentinel -1 values that Split() writes for singleton buckets.
                // MatchLength with a negative index would throw IndexOutOfRangeException.
                int x = I[start] >= 0 ? MatchLength(oldData, I[start], newData, newOffset) : 0;
                int y = I[end]   >= 0 ? MatchLength(oldData, I[end],   newData, newOffset) : 0;

                if (x > y)
                {
                    pos = I[start] >= 0 ? I[start] : 0;
                    return x;
                }
                else
                {
                    pos = I[end] >= 0 ? I[end] : 0;
                    return y;
                }
            }

            int mid = start + (end - start) / 2;
            if (CompareBytes(oldData, I[mid], newData, newOffset) < 0)
            {
                return Search(I, oldData, newData, newOffset, mid, end, out pos);
            }
            else
            {
                return Search(I, oldData, newData, newOffset, start, mid, out pos);
            }
        }

        private static void Split(int[] I, int[] v, int start, int len, int h)
        {
            // The stock implementation recurses on two sub-buckets per level; pathological inputs
            // can drive recursion depth to O(n) and overflow the stack. An explicit stack of
            // pending sub-buckets keeps the algorithm identical (h never changes across the
            // recursion, so it stays out of the stack) while bounding managed stack usage. The
            // stack lives in two pooled int arrays with doubling growth — no per-push allocation.
            int cap = 256;
            var stackStart = new int[cap];
            var stackLen = new int[cap];
            int sp = 0;
            stackStart[0] = start;
            stackLen[0] = len;
            sp = 1;

            while (sp > 0)
            {
                sp--;
                start = stackStart[sp];
                len = stackLen[sp];

            if (len < 16)
            {
                int j;
                for (int k = start; k < start + len; k += j)
                {
                    j = 1;
                    int x = v[I[k] + h];
                    for (int i = 1; k + i < start + len; i++)
                    {
                        if (v[I[k + i] + h] < x)
                        {
                            x = v[I[k + i] + h];
                            j = 0;
                        }
                        if (v[I[k + i] + h] == x)
                        {
                            int tmp = I[k + j];
                            I[k + j] = I[k + i];
                            I[k + i] = tmp;
                            j++;
                        }
                    }
                    for (int i = 0; i < j; i++)
                        v[I[k + i]] = k + j - 1;
                    if (j == 1)
                        I[k] = -1;
                }
                continue; // leaf done; process remaining sub-buckets
            }

            int x2 = v[I[start + len / 2] + h];
            int jj = 0;
            int kk = 0;
            for (int i2 = 0; i2 < len; i2++)
            {
                if (v[I[start + i2] + h] < x2) jj++;
                if (v[I[start + i2] + h] == x2) kk++;
            }
            jj += start;
            kk += jj;

            int i3 = start;
            int j3 = 0;
            int k3 = 0;
            while (i3 < jj)
            {
                if (v[I[i3] + h] < x2)
                {
                    i3++;
                }
                else if (v[I[i3] + h] == x2)
                {
                    int tmp = I[i3];
                    I[i3] = I[jj + j3];
                    I[jj + j3] = tmp;
                    j3++;
                }
                else
                {
                    int tmp = I[i3];
                    I[i3] = I[kk + k3];
                    I[kk + k3] = tmp;
                    k3++;
                }
            }

            while (jj + j3 < kk)
            {
                if (v[I[jj + j3] + h] == x2)
                {
                    j3++;
                }
                else
                {
                    int tmp = I[jj + j3];
                    I[jj + j3] = I[kk + k3];
                    I[kk + k3] = tmp;
                    k3++;
                }
            }

            if (jj > start)
            {
                if (sp == cap)
                {
                    cap *= 2;
                    Array.Resize(ref stackStart, cap);
                    Array.Resize(ref stackLen, cap);
                }
                stackStart[sp] = start;
                stackLen[sp] = jj - start;
                sp++;
            }

            for (int i2 = 0; i2 < kk - jj; i2++)
                v[I[jj + i2]] = kk - 1;
            if (jj == kk - 1)
                I[jj] = -1;

            if (start + len > kk)
            {
                if (sp == cap)
                {
                    cap *= 2;
                    Array.Resize(ref stackStart, cap);
                    Array.Resize(ref stackLen, cap);
                }
                stackStart[sp] = kk;
                stackLen[sp] = start + len - kk;
                sp++;
            }
            }
        }

        private static int[] SuffixSort(byte[] oldData, CancellationToken cancellationToken)
        {
            // Empty input: no suffixes to sort, return sentinel-only array.
            if (oldData.Length == 0)
                return new int[1] { 0 };

            var buckets = new int[256];

            for (int i = 0; i < oldData.Length; i++)
                buckets[oldData[i]]++;
            for (int i = 1; i < 256; i++)
                buckets[i] += buckets[i - 1];
            for (int i = 255; i > 0; i--)
                buckets[i] = buckets[i - 1];
            buckets[0] = 0;

            var I = new int[oldData.Length + 1];
            for (int i = 0; i < oldData.Length; i++)
                I[++buckets[oldData[i]]] = i;

            // Allocate extra space for h-doubling access pattern in Split.
            // During suffix sort, v[I[k] + h] is accessed where h doubles
            // from 1 each iteration. I[k] is in [0, oldsize] and h can reach
            // the next power of 2 >= oldsize (e.g. oldsize=3 -> h reaches 4).
            // The original C BSDIFF relies on undefined behaviour here;
            // in managed code we must size the buffer to oldsize + maxH + 1.
            int maxH = 1;
            while (maxH < oldData.Length)
                maxH <<= 1;
            var v = new int[oldData.Length + maxH + 1];
            for (int i = 0; i < oldData.Length; i++)
                v[i] = buckets[oldData[i]];

            for (int i = 1; i < 256; i++)
            {
                if (buckets[i] == buckets[i - 1] + 1)
                {
                    I[buckets[i]] = -1;
                }
            }

            I[0] = oldData.Length;
            v[oldData.Length] = 0;

            for (int h = 1; I[0] != -(oldData.Length + 1); h += h)
            {
                // One checkpoint per doubling round keeps cancellation latency bounded
                // without touching the inner sorting loops.
                cancellationToken.ThrowIfCancellationRequested();
                int len = 0;
                int i = 0;
                while (i < oldData.Length + 1)
                {
                    if (I[i] < 0)
                    {
                        len -= I[i];
                        i -= I[i];
                    }
                    else
                    {
                        if (len != 0)
                            I[i - len] = -len;
                        len = v[I[i]] + 1 - i;
                        Split(I, v, i, len, h);
                        i += len;
                        len = 0;
                    }
                }
                if (len != 0)
                    I[i - len] = -len;
            }

            for (int i = 0; i < oldData.Length + 1; i++)
                I[v[i]] = i;

            return I;
        }

        #endregion Private Methods
    }
}
