using System;
using System.Text;

namespace TaleOfTwoWaters.SnowfoxParts.Bundles
{
	internal sealed class ByteCursor
	{
		private readonly byte[] data;

		private readonly int end;

		private readonly bool bigEndian;

		internal int Position;

		internal int End => end;

		internal int Remaining => end - Position;

		internal ByteCursor(byte[] data, int start, int length, bool bigEndian)
		{
			if (data == null)
			{
				throw new ArgumentNullException("data");
			}
			if (start < 0 || length < 0 || start > data.Length - length)
			{
				throw new FormatException($"range {start}+{length} lies outside {data.Length} bytes");
			}
			this.data = data;
			Position = start;
			end = start + length;
			this.bigEndian = bigEndian;
		}

		private void Need(long count)
		{
			if (count < 0 || count > end - Position)
			{
				throw new FormatException($"unexpected end of data at byte {Position} (needed {count}, {end - Position} left)");
			}
		}

		internal byte U8()
		{
			Need(1L);
			return data[Position++];
		}

		internal bool Bool()
		{
			return U8() != 0;
		}

		internal ushort U16()
		{
			Need(2L);
			int num = data[Position];
			int num2 = data[Position + 1];
			Position += 2;
			return (ushort)(bigEndian ? ((num << 8) | num2) : ((num2 << 8) | num));
		}

		internal short I16()
		{
			return (short)U16();
		}

		internal uint U32()
		{
			Need(4L);
			uint num = data[Position];
			uint num2 = data[Position + 1];
			uint num3 = data[Position + 2];
			uint num4 = data[Position + 3];
			Position += 4;
			if (!bigEndian)
			{
				return (num4 << 24) | (num3 << 16) | (num2 << 8) | num;
			}
			return (num << 24) | (num2 << 16) | (num3 << 8) | num4;
		}

		internal int I32()
		{
			return (int)U32();
		}

		internal long I64()
		{
			ulong num = U32();
			ulong num2 = U32();
			if (!bigEndian)
			{
				return (long)((num2 << 32) | num);
			}
			return (long)((num << 32) | num2);
		}

		internal int Count(int minBytesPerItem, string what)
		{
			int position = Position;
			int num = I32();
			if (num < 0 || (minBytesPerItem > 0 && (long)num * (long)minBytesPerItem > Remaining))
			{
				throw new FormatException($"implausible {what} count {num} at byte {position}");
			}
			return num;
		}

		internal void Skip(long count)
		{
			Need(count);
			Position += (int)count;
		}

		internal byte[] Bytes(int count)
		{
			Need(count);
			byte[] array = new byte[count];
			Buffer.BlockCopy(data, Position, array, 0, count);
			Position += count;
			return array;
		}

		internal string CString()
		{
			int position = Position;
			while (Position < end && data[Position] != 0)
			{
				Position++;
			}
			if (Position >= end)
			{
				throw new FormatException($"unterminated string starting at byte {position}");
			}
			string result = Encoding.UTF8.GetString(data, position, Position - position);
			Position++;
			return result;
		}

		internal void Align(int alignment, int origin)
		{
			int num = Position - origin;
			int num2 = (alignment - num % alignment) % alignment;
			Need(num2);
			Position += num2;
		}
	}
}
