// LZMA SDK — vendored from the official LZMA SDK 26.06 (https://www.7-zip.org/sdk.html,
// GitHub: ip7z/7zip releases). Written by Igor Pavlov and placed in the public domain.
// Local modifications (plumbing only, algorithm code unchanged):
//   - namespaces renamed SevenZip.* -> GeneralUpdate.Differential.Compression.*
//   - types made internal (only LzmaCompressionProvider is public API)
//   - unused files (CRC / InBuffer / OutBuffer) removed
//   - LzmaDecoder.cs gained incremental decode plumbing (fields + DecodeChunk)

// IMatchFinder.cs

#nullable disable
using System;

namespace GeneralUpdate.Differential.Compression.LZ
{
	interface IInWindowStream
	{
		void SetStream(System.IO.Stream inStream);
		void Init();
		void ReleaseStream();
		Byte GetIndexByte(Int32 index);
		UInt32 GetMatchLen(Int32 index, UInt32 distance, UInt32 limit);
		UInt32 GetNumAvailableBytes();
	}

	interface IMatchFinder : IInWindowStream
	{
		void Create(UInt32 historySize, UInt32 keepAddBufferBefore,
				UInt32 matchMaxLen, UInt32 keepAddBufferAfter);
		UInt32 GetMatches(UInt32[] distances);
		void Skip(UInt32 num);
	}
}
