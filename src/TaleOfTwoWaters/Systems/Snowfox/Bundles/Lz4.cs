using System;

namespace TaleOfTwoWaters.SnowfoxParts.Bundles
{
	internal static class Lz4
	{
		internal static void Decode(byte[] src, int srcOffset, int srcLength, byte[] dst, int dstOffset, int dstLength)
		{
			if (srcOffset < 0 || srcLength < 0 || srcOffset > src.Length - srcLength || dstOffset < 0 || dstLength < 0 || dstOffset > dst.Length - dstLength)
			{
				throw new ArgumentException("LZ4: buffer range out of bounds");
			}
			int sp = srcOffset;
			int num = srcOffset + srcLength;
			int num2 = dstOffset;
			int num3 = dstOffset + dstLength;
			while (sp < num)
			{
				int num4 = src[sp++];
				int num5 = num4 >> 4;
				if (num5 == 15)
				{
					num5 += ReadLength(src, ref sp, num);
				}
				if (num5 > num - sp || num5 > num3 - num2)
				{
					throw Corrupt("literal run past the end", sp, num2 - dstOffset);
				}
				Buffer.BlockCopy(src, sp, dst, num2, num5);
				sp += num5;
				num2 += num5;
				if (sp == num)
				{
					break;
				}
				if (num - sp < 2)
				{
					throw Corrupt("truncated match offset", sp, num2 - dstOffset);
				}
				int num6 = src[sp] | (src[sp + 1] << 8);
				sp += 2;
				if (num6 == 0 || num6 > num2 - dstOffset)
				{
					throw Corrupt($"match offset {num6} points before the start", sp, num2 - dstOffset);
				}
				int num7 = num4 & 0xF;
				if (num7 == 15)
				{
					num7 += ReadLength(src, ref sp, num);
				}
				num7 += 4;
				if (num7 > num3 - num2)
				{
					throw Corrupt("match past the end of the output", sp, num2 - dstOffset);
				}
				int num8 = num2 - num6;
				if (num6 >= num7)
				{
					Buffer.BlockCopy(dst, num8, dst, num2, num7);
					num2 += num7;
					continue;
				}
				for (int i = 0; i < num7; i++)
				{
					dst[num2++] = dst[num8 + i];
				}
			}
			if (num2 != num3)
			{
				throw new FormatException($"LZ4: decoded {num2 - dstOffset} bytes, expected {dstLength}");
			}
		}

		private static int ReadLength(byte[] src, ref int sp, int sEnd)
		{
			int num = 0;
			int num2;
			do
			{
				if (sp >= sEnd)
				{
					throw Corrupt("truncated length", sp, -1);
				}
				num2 = src[sp++];
				num += num2;
				if (num < 0)
				{
					throw Corrupt("length overflow", sp, -1);
				}
			}
			while (num2 == 255);
			return num;
		}

		private static FormatException Corrupt(string what, int sp, int decoded)
		{
			return new FormatException($"LZ4: {what} (input byte {sp}, {decoded} bytes decoded)");
		}
	}
}
