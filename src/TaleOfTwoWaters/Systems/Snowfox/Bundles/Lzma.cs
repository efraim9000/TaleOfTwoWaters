using System;

namespace TaleOfTwoWaters.SnowfoxParts.Bundles
{
	internal sealed class Lzma
	{
		private const int NumStates = 12;

		private const int PosStatesBits = 4;

		private const int NumLenToPosStates = 4;

		private const int EndPosModelIndex = 14;

		private const int NumFullDistances = 128;

		private const int NumAlignBits = 4;

		private const int MatchMinLen = 2;

		private const ushort ProbInit = 1024;

		private readonly byte[] input;

		private int inPos;

		private readonly int inEnd;

		private int overrun;

		private uint range;

		private uint code;

		private readonly ushort[] isMatch = New(192);

		private readonly ushort[] isRep = New(12);

		private readonly ushort[] isRepG0 = New(12);

		private readonly ushort[] isRepG1 = New(12);

		private readonly ushort[] isRepG2 = New(12);

		private readonly ushort[] isRep0Long = New(192);

		private readonly ushort[] posSlot = New(256);

		private readonly ushort[] posDecoders = New(114);

		private readonly ushort[] posAlign = New(16);

		private readonly ushort[] lenModel = New(514);

		private readonly ushort[] repLenModel = New(514);

		private readonly ushort[] literals;

		private readonly int lc;

		private readonly int lp;

		private readonly int pb;

		private const int LenLow = 2;

		private const int LenMid = 130;

		private const int LenHigh = 258;

		private const int LenModelSize = 514;

		private Lzma(byte[] input, int start, int length, int lc, int lp, int pb)
		{
			this.input = input;
			inPos = start;
			inEnd = start + length;
			this.lc = lc;
			this.lp = lp;
			this.pb = pb;
			literals = New(768 << lc + lp);
		}

		internal static void Decode(byte[] src, int srcOffset, int srcLength, byte[] dst, int dstOffset, int dstLength)
		{
			if (srcOffset < 0 || srcLength < 0 || srcOffset > src.Length - srcLength || dstOffset < 0 || dstLength < 0 || dstOffset > dst.Length - dstLength)
			{
				throw new ArgumentException("LZMA: buffer range out of bounds");
			}
			if (srcLength < 10)
			{
				throw new FormatException("LZMA: block too short");
			}
			int num = src[srcOffset];
			if (num >= 225)
			{
				throw new FormatException($"LZMA: bad properties byte {num}");
			}
			int num2 = num % 9;
			num /= 9;
			int num3 = num % 5;
			int num4 = num / 5;
			new Lzma(src, srcOffset + 5, srcLength - 5, num2, num3, num4).Run(dst, dstOffset, dstLength);
		}

		private static ushort[] New(int size)
		{
			ushort[] array = new ushort[size];
			for (int i = 0; i < array.Length; i++)
			{
				array[i] = 1024;
			}
			return array;
		}

		private uint NextByte()
		{
			if (inPos < inEnd)
			{
				return input[inPos++];
			}
			if (++overrun > 8)
			{
				throw new FormatException("LZMA: compressed data ended early");
			}
			return 0u;
		}

		private void InitRange()
		{
			range = uint.MaxValue;
			code = 0u;
			for (int i = 0; i < 5; i++)
			{
				code = (code << 8) | NextByte();
			}
		}

		private int Bit(ushort[] probs, int index)
		{
			uint num = probs[index];
			uint num2 = (range >> 11) * num;
			int result;
			if (code < num2)
			{
				range = num2;
				probs[index] = (ushort)(num + (2048 - num >> 5));
				result = 0;
			}
			else
			{
				range -= num2;
				code -= num2;
				probs[index] = (ushort)(num - (num >> 5));
				result = 1;
			}
			if (range < 16777216)
			{
				range <<= 8;
				code = (code << 8) | NextByte();
			}
			return result;
		}

		private uint DirectBits(int count)
		{
			uint num = 0u;
			while (count > 0)
			{
				range >>= 1;
				uint num2 = code - range >> 31;
				code -= range & (num2 - 1);
				num = (num << 1) | (1 - num2);
				if (range < 16777216)
				{
					range <<= 8;
					code = (code << 8) | NextByte();
				}
				count--;
			}
			return num;
		}

		private int BitTree(ushort[] probs, int offset, int numBits)
		{
			int num = 1;
			for (int i = 0; i < numBits; i++)
			{
				num = (num << 1) + Bit(probs, offset + num);
			}
			return num - (1 << numBits);
		}

		private int ReverseBitTree(ushort[] probs, int offset, int numBits)
		{
			int num = 1;
			int num2 = 0;
			for (int i = 0; i < numBits; i++)
			{
				int num3 = Bit(probs, offset + num);
				num = (num << 1) + num3;
				num2 |= num3 << i;
			}
			return num2;
		}

		private int DecodeLength(ushort[] model, int posState)
		{
			if (Bit(model, 0) == 0)
			{
				return BitTree(model, 2 + (posState << 3), 3);
			}
			if (Bit(model, 1) == 0)
			{
				return 8 + BitTree(model, 130 + (posState << 3), 3);
			}
			return 16 + BitTree(model, 258, 8);
		}

		private void Run(byte[] output, int start, int size)
		{
			InitRange();
			int num = (1 << pb) - 1;
			int num2 = (1 << lp) - 1;
			int num3 = 0;
			uint num4 = 0u;
			uint num5 = 0u;
			uint num6 = 0u;
			uint num7 = 0u;
			int num8 = 0;
			while (num8 < size)
			{
				int num9 = num8 & num;
				if (Bit(isMatch, (num3 << 4) + num9) == 0)
				{
					int num10 = ((num8 > 0) ? output[start + num8 - 1] : 0);
					int num11 = 768 * (((num8 & num2) << lc) + (num10 >> 8 - lc));
					int num12 = 1;
					if (num3 >= 7)
					{
						if (num4 >= (uint)num8)
						{
							throw Corrupt("literal match byte before the start", num8);
						}
						int num13 = output[start + num8 - (int)num4 - 1];
						int num14;
						int num15;
						do
						{
							num14 = (num13 >> 7) & 1;
							num13 <<= 1;
							num15 = Bit(literals, num11 + (1 + num14 << 8) + num12);
							num12 = (num12 << 1) | num15;
						}
						while (num14 == num15 && num12 < 256);
					}
					while (num12 < 256)
					{
						num12 = (num12 << 1) | Bit(literals, num11 + num12);
					}
					output[start + num8++] = (byte)num12;
					num3 = ((num3 >= 4) ? ((num3 < 10) ? (num3 - 3) : (num3 - 6)) : 0);
					continue;
				}
				int num17;
				if (Bit(isRep, num3) == 1)
				{
					if (num8 == 0)
					{
						throw Corrupt("repeat match at the start", num8);
					}
					if (Bit(isRepG0, num3) == 0)
					{
						if (Bit(isRep0Long, (num3 << 4) + num9) == 0)
						{
							num3 = ((num3 < 7) ? 9 : 11);
							output[start + num8] = output[start + num8 - (int)num4 - 1];
							num8++;
							continue;
						}
					}
					else
					{
						uint num16;
						if (Bit(isRepG1, num3) == 0)
						{
							num16 = num5;
						}
						else
						{
							if (Bit(isRepG2, num3) == 0)
							{
								num16 = num6;
							}
							else
							{
								num16 = num7;
								num7 = num6;
							}
							num6 = num5;
						}
						num5 = num4;
						num4 = num16;
					}
					num17 = DecodeLength(repLenModel, num9);
					num3 = ((num3 < 7) ? 8 : 11);
				}
				else
				{
					num7 = num6;
					num6 = num5;
					num5 = num4;
					num17 = DecodeLength(lenModel, num9);
					num3 = ((num3 < 7) ? 7 : 10);
					int num18 = ((num17 < 4) ? num17 : 3);
					int num19 = BitTree(posSlot, num18 << 6, 6);
					if (num19 >= 4)
					{
						int num20 = (num19 >> 1) - 1;
						num4 = (uint)((2 | (num19 & 1)) << num20);
						if (num19 < 14)
						{
							num4 += (uint)ReverseBitTree(posDecoders, (int)num4 - num19 - 1, num20);
						}
						else
						{
							num4 += DirectBits(num20 - 4) << 4;
							num4 += (uint)ReverseBitTree(posAlign, 0, 4);
						}
					}
					else
					{
						num4 = (uint)num19;
					}
					if (num4 == uint.MaxValue)
					{
						break;
					}
				}
				num17 += 2;
				if (num4 >= (uint)num8)
				{
					throw Corrupt($"match distance {num4 + 1} before the start", num8);
				}
				int num21 = start + num8 - (int)num4 - 1;
				int num22 = Math.Min(num17, size - num8);
				int num23 = start + num8;
				for (int i = 0; i < num22; i++)
				{
					output[num23 + i] = output[num21 + i];
				}
				num8 += num22;
			}
			if (num8 != size)
			{
				throw new FormatException($"LZMA: decoded {num8} bytes, expected {size}");
			}
		}

		private static FormatException Corrupt(string what, int pos)
		{
			return new FormatException($"LZMA: {what} (at output byte {pos})");
		}
	}
}
