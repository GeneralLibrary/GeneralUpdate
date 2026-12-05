// LZMA SDK — vendored from the official LZMA SDK 26.06 (https://www.7-zip.org/sdk.html,
// GitHub: ip7z/7zip releases). Written by Igor Pavlov and placed in the public domain.
// Local modifications (plumbing only, algorithm code unchanged):
//   - namespaces renamed SevenZip.* -> GeneralUpdate.Differential.Compression.*
//   - types made internal (only LzmaCompressionProvider is public API)
//   - unused files (CRC / InBuffer / OutBuffer) removed
//   - LzmaDecoder.cs gained incremental decode plumbing (fields + DecodeChunk)

// LzmaDecoder.cs

#nullable disable
using System;

namespace GeneralUpdate.Differential.Compression.LZMA
{
	using RangeCoder;

	internal class Decoder : ICoder, ISetDecoderProperties // ,System.IO.Stream
	{
		class LenDecoder
		{
			BitDecoder m_Choice = new BitDecoder();
			BitDecoder m_Choice2 = new BitDecoder();
			BitTreeDecoder[] m_LowCoder = new BitTreeDecoder[Base.kNumPosStatesMax];
			BitTreeDecoder[] m_MidCoder = new BitTreeDecoder[Base.kNumPosStatesMax];
			BitTreeDecoder m_HighCoder = new BitTreeDecoder(Base.kNumHighLenBits);
			uint m_NumPosStates = 0;

			public void Create(uint numPosStates)
			{
				for (uint posState = m_NumPosStates; posState < numPosStates; posState++)
				{
					m_LowCoder[posState] = new BitTreeDecoder(Base.kNumLowLenBits);
					m_MidCoder[posState] = new BitTreeDecoder(Base.kNumMidLenBits);
				}
				m_NumPosStates = numPosStates;
			}

			public void Init()
			{
				m_Choice.Init();
				for (uint posState = 0; posState < m_NumPosStates; posState++)
				{
					m_LowCoder[posState].Init();
					m_MidCoder[posState].Init();
				}
				m_Choice2.Init();
				m_HighCoder.Init();
			}

			public uint Decode(RangeCoder.Decoder rangeDecoder, uint posState)
			{
				if (m_Choice.Decode(rangeDecoder) == 0)
					return m_LowCoder[posState].Decode(rangeDecoder);
				else
				{
					uint symbol = Base.kNumLowLenSymbols;
					if (m_Choice2.Decode(rangeDecoder) == 0)
						symbol += m_MidCoder[posState].Decode(rangeDecoder);
					else
					{
						symbol += Base.kNumMidLenSymbols;
						symbol += m_HighCoder.Decode(rangeDecoder);
					}
					return symbol;
				}
			}
		}

		class LiteralDecoder
		{
			struct Decoder2
			{
				BitDecoder[] m_Decoders;
				public void Create() { m_Decoders = new BitDecoder[0x300]; }
				public void Init() { for (int i = 0; i < 0x300; i++) m_Decoders[i].Init(); }

				public byte DecodeNormal(RangeCoder.Decoder rangeDecoder)
				{
					uint symbol = 1;
					do
						symbol = (symbol << 1) | m_Decoders[symbol].Decode(rangeDecoder);
					while (symbol < 0x100);
					return (byte)symbol;
				}

				public byte DecodeWithMatchByte(RangeCoder.Decoder rangeDecoder, byte matchByte)
				{
					uint symbol = 1;
					do
					{
						uint matchBit = (uint)(matchByte >> 7) & 1;
						matchByte <<= 1;
						uint bit = m_Decoders[((1 + matchBit) << 8) + symbol].Decode(rangeDecoder);
						symbol = (symbol << 1) | bit;
						if (matchBit != bit)
						{
							while (symbol < 0x100)
								symbol = (symbol << 1) | m_Decoders[symbol].Decode(rangeDecoder);
							break;
						}
					}
					while (symbol < 0x100);
					return (byte)symbol;
				}
			}

			Decoder2[] m_Coders;
			int m_NumPrevBits;
			int m_NumPosBits;
			uint m_PosMask;

			public void Create(int numPosBits, int numPrevBits)
			{
				if (m_Coders != null && m_NumPrevBits == numPrevBits &&
					m_NumPosBits == numPosBits)
					return;
				m_NumPosBits = numPosBits;
				m_PosMask = ((uint)1 << numPosBits) - 1;
				m_NumPrevBits = numPrevBits;
				uint numStates = (uint)1 << (m_NumPrevBits + m_NumPosBits);
				m_Coders = new Decoder2[numStates];
				for (uint i = 0; i < numStates; i++)
					m_Coders[i].Create();
			}

			public void Init()
			{
				uint numStates = (uint)1 << (m_NumPrevBits + m_NumPosBits);
				for (uint i = 0; i < numStates; i++)
					m_Coders[i].Init();
			}

			uint GetState(uint pos, byte prevByte)
			{ return ((pos & m_PosMask) << m_NumPrevBits) + (uint)(prevByte >> (8 - m_NumPrevBits)); }

			public byte DecodeNormal(RangeCoder.Decoder rangeDecoder, uint pos, byte prevByte)
			{ return m_Coders[GetState(pos, prevByte)].DecodeNormal(rangeDecoder); }

			public byte DecodeWithMatchByte(RangeCoder.Decoder rangeDecoder, uint pos, byte prevByte, byte matchByte)
			{ return m_Coders[GetState(pos, prevByte)].DecodeWithMatchByte(rangeDecoder, matchByte); }
		};

		LZ.OutWindow m_OutWindow = new LZ.OutWindow();
		RangeCoder.Decoder m_RangeDecoder = new RangeCoder.Decoder();

		BitDecoder[] m_IsMatchDecoders = new BitDecoder[Base.kNumStates << Base.kNumPosStatesBitsMax];
		BitDecoder[] m_IsRepDecoders = new BitDecoder[Base.kNumStates];
		BitDecoder[] m_IsRepG0Decoders = new BitDecoder[Base.kNumStates];
		BitDecoder[] m_IsRepG1Decoders = new BitDecoder[Base.kNumStates];
		BitDecoder[] m_IsRepG2Decoders = new BitDecoder[Base.kNumStates];
		BitDecoder[] m_IsRep0LongDecoders = new BitDecoder[Base.kNumStates << Base.kNumPosStatesBitsMax];

		BitTreeDecoder[] m_PosSlotDecoder = new BitTreeDecoder[Base.kNumLenToPosStates];
		BitDecoder[] m_PosDecoders = new BitDecoder[Base.kNumFullDistances - Base.kEndPosModelIndex];

		BitTreeDecoder m_PosAlignDecoder = new BitTreeDecoder(Base.kNumAlignBits);

		LenDecoder m_LenDecoder = new LenDecoder();
		LenDecoder m_RepLenDecoder = new LenDecoder();

		LiteralDecoder m_LiteralDecoder = new LiteralDecoder();

		uint m_DictionarySize;
		uint m_DictionarySizeCheck;

		uint m_PosStateMask;

		public Decoder()
		{
			m_DictionarySize = 0xFFFFFFFF;
			for (int i = 0; i < Base.kNumLenToPosStates; i++)
				m_PosSlotDecoder[i] = new BitTreeDecoder(Base.kNumPosSlotBits);
		}

		void SetDictionarySize(uint dictionarySize)
		{
			if (m_DictionarySize != dictionarySize)
			{
				m_DictionarySize = dictionarySize;
				m_DictionarySizeCheck = Math.Max(m_DictionarySize, 1);
				uint blockSize = Math.Max(m_DictionarySizeCheck, (1 << 12));
				m_OutWindow.Create(blockSize);
			}
		}

		void SetLiteralProperties(int lp, int lc)
		{
			if (lp > 8)
				throw new InvalidParamException();
			if (lc > 8)
				throw new InvalidParamException();
			m_LiteralDecoder.Create(lp, lc);
		}

		void SetPosBitsProperties(int pb)
		{
			if (pb > Base.kNumPosStatesBitsMax)
				throw new InvalidParamException();
			uint numPosStates = (uint)1 << pb;
			m_LenDecoder.Create(numPosStates);
			m_RepLenDecoder.Create(numPosStates);
			m_PosStateMask = numPosStates - 1;
		}

		bool _solid = false;
		void Init(System.IO.Stream inStream, System.IO.Stream outStream)
		{
			m_RangeDecoder.Init(inStream);
			m_OutWindow.Init(outStream, _solid);

			uint i;
			for (i = 0; i < Base.kNumStates; i++)
			{
				for (uint j = 0; j <= m_PosStateMask; j++)
				{
					uint index = (i << Base.kNumPosStatesBitsMax) + j;
					m_IsMatchDecoders[index].Init();
					m_IsRep0LongDecoders[index].Init();
				}
				m_IsRepDecoders[i].Init();
				m_IsRepG0Decoders[i].Init();
				m_IsRepG1Decoders[i].Init();
				m_IsRepG2Decoders[i].Init();
			}

			m_LiteralDecoder.Init();
			for (i = 0; i < Base.kNumLenToPosStates; i++)
				m_PosSlotDecoder[i].Init();
			// m_PosSpecDecoder.Init();
			for (i = 0; i < Base.kNumFullDistances - Base.kEndPosModelIndex; i++)
				m_PosDecoders[i].Init();

			m_LenDecoder.Init();
			m_RepLenDecoder.Init();
			m_PosAlignDecoder.Init();
		}

		// ---- GeneralUpdate incremental decode plumbing (algorithm code unchanged) ----
		// The stock Code() keeps its LZMA state in method locals, so it cannot resume across calls.
		// The very same state now lives in the _inc* fields; TryDecodeSymbol() contains the stock
		// loop body verbatim (with 'break' -> 'return false' and 'continue' -> 'return true').

		Base.State _incState = new Base.State();
		uint _incRep0, _incRep1, _incRep2, _incRep3;
		UInt64 _incNowPos64;
		Int64 _incOutSize;      // -1: unknown size, terminate on the end marker
		bool _incFinished;
		bool _incActive;

		void BeginDecodeState(System.IO.Stream inStream, Int64 outSize)
		{
			Init(inStream, null);

			_incState = new Base.State();
			_incState.Init();
			_incRep0 = _incRep1 = _incRep2 = _incRep3 = 0;
			_incNowPos64 = 0;
			_incOutSize = outSize;
			_incFinished = false;
			_incActive = true;
		}

		/// <summary>Decodes one LZMA symbol. Returns false when the stream's end marker was met.</summary>
		bool TryDecodeSymbol()
		{
			// Note: the stock Code() special-cased the first symbol as an unconditional literal.
			// That shortcut assumes outSize > 0; with an unknown size (-1) an empty stream encodes
			// a match-shaped end marker as the very first symbol, so the general loop body below
			// handles position 0 as well (at position 0 the state is a char state and the window
			// is empty, so a literal is decoded unless the symbol is the end marker).

			uint posState = (uint)_incNowPos64 & m_PosStateMask;
			if (m_IsMatchDecoders[(_incState.Index << Base.kNumPosStatesBitsMax) + posState].Decode(m_RangeDecoder) == 0)
			{
				byte b;
				byte prevByte = m_OutWindow.GetByte(0);
				if (!_incState.IsCharState())
					b = m_LiteralDecoder.DecodeWithMatchByte(m_RangeDecoder,
						(uint)_incNowPos64, prevByte, m_OutWindow.GetByte(_incRep0));
				else
					b = m_LiteralDecoder.DecodeNormal(m_RangeDecoder, (uint)_incNowPos64, prevByte);
				m_OutWindow.PutByte(b);
				_incState.UpdateChar();
				_incNowPos64++;
				return true;
			}
			else
			{
				uint len;
				if (m_IsRepDecoders[_incState.Index].Decode(m_RangeDecoder) == 1)
				{
					if (m_IsRepG0Decoders[_incState.Index].Decode(m_RangeDecoder) == 0)
					{
						if (m_IsRep0LongDecoders[(_incState.Index << Base.kNumPosStatesBitsMax) + posState].Decode(m_RangeDecoder) == 0)
						{
							_incState.UpdateShortRep();
							m_OutWindow.PutByte(m_OutWindow.GetByte(_incRep0));
							_incNowPos64++;
							return true;
						}
					}
					else
					{
						UInt32 distance;
						if (m_IsRepG1Decoders[_incState.Index].Decode(m_RangeDecoder) == 0)
						{
							distance = _incRep1;
						}
						else
						{
							if (m_IsRepG2Decoders[_incState.Index].Decode(m_RangeDecoder) == 0)
								distance = _incRep2;
							else
							{
								distance = _incRep3;
								_incRep3 = _incRep2;
							}
							_incRep2 = _incRep1;
						}
						_incRep1 = _incRep0;
						_incRep0 = distance;
					}
					len = m_RepLenDecoder.Decode(m_RangeDecoder, posState) + Base.kMatchMinLen;
					_incState.UpdateRep();
				}
				else
				{
					_incRep3 = _incRep2;
					_incRep2 = _incRep1;
					_incRep1 = _incRep0;
					len = Base.kMatchMinLen + m_LenDecoder.Decode(m_RangeDecoder, posState);
					_incState.UpdateMatch();
					uint posSlot = m_PosSlotDecoder[Base.GetLenToPosState(len)].Decode(m_RangeDecoder);
					if (posSlot >= Base.kStartPosModelIndex)
					{
						int numDirectBits = (int)((posSlot >> 1) - 1);
						_incRep0 = ((2 | (posSlot & 1)) << numDirectBits);
						if (posSlot < Base.kEndPosModelIndex)
							_incRep0 += BitTreeDecoder.ReverseDecode(m_PosDecoders,
									_incRep0 - posSlot - 1, m_RangeDecoder, numDirectBits);
						else
						{
							_incRep0 += (m_RangeDecoder.DecodeDirectBits(
								numDirectBits - Base.kNumAlignBits) << Base.kNumAlignBits);
							_incRep0 += m_PosAlignDecoder.ReverseDecode(m_RangeDecoder);
						}
					}
					else
						_incRep0 = posSlot;
				}
				if (_incRep0 >= m_OutWindow.TrainSize + _incNowPos64 || _incRep0 >= m_DictionarySizeCheck)
				{
					if (_incRep0 == 0xFFFFFFFF)
						return false;
					throw new DataErrorException();
				}
				m_OutWindow.CopyBlock(_incRep0, len);
				_incNowPos64 += len;
				return true;
			}
		}

		/// <summary>Begins an incremental decode over <paramref name="inStream"/>. SetDecoderProperties
		/// must have been called. outSize: exact decoded size, or -1 when unknown (end-marker terminated).</summary>
		internal void BeginIncrementalDecode(System.IO.Stream inStream, Int64 outSize)
		{
			BeginDecodeState(inStream, outSize);
		}

		/// <summary>
		/// Decodes up to <paramref name="count"/> bytes, pushing them into <paramref name="chunkTarget"/>
		/// (a fresh write-position stream). Returns the number of bytes produced; 0 signals the stream is
		/// finished (size reached or end marker decoded). Call repeatedly to drain the stream.
		/// </summary>
		internal int DecodeChunk(System.IO.Stream chunkTarget, int count)
		{
			if (!_incActive || _incFinished)
				return 0;

			// solid=true keeps the sliding window and its position; only the write target changes.
			m_OutWindow.Init(chunkTarget, true);

			try
			{
				int produced = 0;
				while (produced < count)
				{
					if (_incOutSize >= 0 && (UInt64)_incOutSize <= _incNowPos64)
					{
						_incFinished = true;
						break;
					}
					if (!TryDecodeSymbol())
					{
						_incFinished = true;
						break;
					}
					m_OutWindow.Flush();
					produced = (int)chunkTarget.Position;
				}
				return produced;
			}
			finally
			{
				// Also on cancellation or a data error: the window must not keep a reference to a
				// chunk target that has gone away.
				m_OutWindow.ReleaseStream();
			}
		}

		public void Code(System.IO.Stream inStream, System.IO.Stream outStream,
			Int64 inSize, Int64 outSize, ICodeProgress progress)
		{
			BeginDecodeState(inStream, outSize);
			// BufferedStream absorbs the per-symbol Flush calls and writes to the target in blocks.
			using (var buffered = new System.IO.BufferedStream(outStream, 1 << 16))
			{
				int produced;
				do
				{
					produced = DecodeChunk(buffered, 1 << 20);
				} while (produced > 0);
				buffered.Flush();
			}
			m_OutWindow.ReleaseStream();
			m_RangeDecoder.ReleaseStream();
		}

		public void SetDecoderProperties(byte[] properties)
		{
			if (properties.Length < 5)
				throw new InvalidParamException();
			int lc = properties[0] % 9;
			int remainder = properties[0] / 9;
			int lp = remainder % 5;
			int pb = remainder / 5;
			if (pb > Base.kNumPosStatesBitsMax)
				throw new InvalidParamException();
			UInt32 dictionarySize = 0;
			for (int i = 0; i < 4; i++)
				dictionarySize += ((UInt32)(properties[1 + i])) << (i * 8);
			SetDictionarySize(dictionarySize);
			SetLiteralProperties(lp, lc);
			SetPosBitsProperties(pb);
		}

		public bool Train(System.IO.Stream stream)
		{
			_solid = true;
			return m_OutWindow.Train(stream);
		}

		/*
		public override bool CanRead { get { return true; }}
		public override bool CanWrite { get { return true; }}
		public override bool CanSeek { get { return true; }}
		public override long Length { get { return 0; }}
		public override long Position
		{
			get { return 0;	}
			set { }
		}
		public override void Flush() { }
		public override int Read(byte[] buffer, int offset, int count) 
		{
			return 0;
		}
		public override void Write(byte[] buffer, int offset, int count)
		{
		}
		public override long Seek(long offset, System.IO.SeekOrigin origin)
		{
			return 0;
		}
		public override void SetLength(long value) {}
		*/
	}
}
