using System;
using System.Text;

namespace TaleOfTwoWaters.SnowfoxParts.Bundles
{
	internal sealed class ByteWriter
	{
		private byte[] buffer;

		private int length;

		private readonly bool bigEndian;

		internal int Length => length;

		internal ByteWriter(bool bigEndian, int capacity = 4096)
		{
			this.bigEndian = bigEndian;
			buffer = new byte[Math.Max(16, capacity)];
		}

		private void Ensure(int extra)
		{
			long num = (long)length + (long)extra;
			if (num > int.MaxValue)
			{
				throw new InvalidOperationException("output larger than 2 GB");
			}
			if (num > buffer.Length)
			{
				long num2 = Math.Max(num, Math.Min((long)buffer.Length * 2L, 2147483647L));
				Array.Resize(ref buffer, (int)num2);
			}
		}

		internal void U8(byte value)
		{
			Ensure(1);
			buffer[length++] = value;
		}

		internal void U16(ushort value)
		{
			Ensure(2);
			if (bigEndian)
			{
				buffer[length] = (byte)(value >> 8);
				buffer[length + 1] = (byte)value;
			}
			else
			{
				buffer[length] = (byte)value;
				buffer[length + 1] = (byte)(value >> 8);
			}
			length += 2;
		}

		internal void U32(uint value)
		{
			Ensure(4);
			Put32(buffer, length, value, bigEndian);
			length += 4;
		}

		internal void I32(int value)
		{
			U32((uint)value);
		}

		internal void I64(long value)
		{
			if (bigEndian)
			{
				U32((uint)((ulong)value >> 32));
				U32((uint)value);
			}
			else
			{
				U32((uint)value);
				U32((uint)((ulong)value >> 32));
			}
		}

		internal void Bytes(byte[] source, int offset, int count)
		{
			if (count != 0)
			{
				Ensure(count);
				Buffer.BlockCopy(source, offset, buffer, length, count);
				length += count;
			}
		}

		internal void Zeros(int count)
		{
			Ensure(count);
			Array.Clear(buffer, length, count);
			length += count;
		}

		internal void CString(string value)
		{
			byte[] bytes = Encoding.UTF8.GetBytes(value);
			Bytes(bytes, 0, bytes.Length);
			U8(0);
		}

		internal void Align(int alignment)
		{
			Zeros((alignment - length % alignment) % alignment);
		}

		internal void PatchU32(int at, uint value)
		{
			Put32(buffer, at, value, bigEndian);
		}

		internal void PatchI64(int at, long value)
		{
			if (bigEndian)
			{
				Put32(buffer, at, (uint)((ulong)value >> 32), big: true);
				Put32(buffer, at + 4, (uint)value, big: true);
			}
			else
			{
				Put32(buffer, at, (uint)value, big: false);
				Put32(buffer, at + 4, (uint)((ulong)value >> 32), big: false);
			}
		}

		internal byte[] ToArray()
		{
			byte[] array = new byte[length];
			Buffer.BlockCopy(buffer, 0, array, 0, length);
			return array;
		}

		private static void Put32(byte[] target, int at, uint value, bool big)
		{
			if (big)
			{
				target[at] = (byte)(value >> 24);
				target[at + 1] = (byte)(value >> 16);
				target[at + 2] = (byte)(value >> 8);
				target[at + 3] = (byte)value;
			}
			else
			{
				target[at] = (byte)value;
				target[at + 1] = (byte)(value >> 8);
				target[at + 2] = (byte)(value >> 16);
				target[at + 3] = (byte)(value >> 24);
			}
		}
	}
}
