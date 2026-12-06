using System;
using System.Collections.Generic;

namespace TaleOfTwoWaters.SnowfoxParts.Bundles
{
	internal sealed class UnityFsArchive
	{
		internal sealed class Node
		{
			internal string Path;

			internal uint Flags;

			internal byte[] Data;

			internal bool IsSerializedFile
			{
				get
				{
					if ((Flags & 4) == 0)
					{
						if (Path.StartsWith("CAB-", StringComparison.Ordinal))
						{
							return Path.IndexOf('.') < 0;
						}
						return false;
					}
					return true;
				}
			}
		}

		private const uint CompressionMask = 63u;

		private const uint BlocksAndDirectoryCombined = 64u;

		private const uint BlocksInfoAtEnd = 128u;

		private const uint OldWebPluginCompatibility = 256u;

		private const uint PaddingAtStartNew = 512u;

		private const uint EncryptionOld = 512u;

		private const uint EncryptionNew = 1024u;

		internal uint FormatVersion;

		internal string PlayerVersion;

		internal string EngineVersion;

		internal uint ArchiveFlags;

		internal bool HeaderAligned;

		internal readonly List<Node> Nodes = new List<Node>();

		internal string Description;

		internal static UnityFsArchive Read(byte[] file)
		{
			ByteCursor byteCursor = new ByteCursor(file, 0, file.Length, bigEndian: true);
			string text = byteCursor.CString();
			if (text != "UnityFS")
			{
				throw new FormatException("not a UnityFS bundle (signature '" + text + "')");
			}
			UnityFsArchive unityFsArchive = new UnityFsArchive
			{
				FormatVersion = byteCursor.U32(),
				PlayerVersion = byteCursor.CString(),
				EngineVersion = byteCursor.CString()
			};
			long num = byteCursor.I64();
			uint num2 = byteCursor.U32();
			uint num3 = byteCursor.U32();
			uint num4 = (unityFsArchive.ArchiveFlags = byteCursor.U32());
			bool flag = UsesNewFlagLayout(unityFsArchive.EngineVersion);
			if ((flag && (num4 & 0x400) != 0) || (!flag && (num4 & 0x200) != 0))
			{
				throw new NotSupportedException("the bundle is encrypted");
			}
			if ((num4 & 0x100) != 0)
			{
				throw new NotSupportedException("old web-plugin bundle layout");
			}
			if (num != file.Length)
			{
				throw new FormatException($"header says {num} bytes, file has {file.Length}");
			}
			unityFsArchive.HeaderAligned = unityFsArchive.FormatVersion >= 7 || AtLeast(unityFsArchive.EngineVersion, 2019, 4, 15);
			if (unityFsArchive.HeaderAligned)
			{
				byteCursor.Align(16, 0);
			}
			byte[] array;
			if ((num4 & 0x80) != 0)
			{
				if (num2 > file.Length)
				{
					throw new FormatException("block table larger than the file");
				}
				array = new byte[num2];
				Buffer.BlockCopy(file, file.Length - (int)num2, array, 0, (int)num2);
			}
			else
			{
				if (num2 > (uint)byteCursor.Remaining)
				{
					throw new FormatException("block table runs past the end of the file");
				}
				array = byteCursor.Bytes((int)num2);
			}
			if (flag && (num4 & 0x200) != 0)
			{
				byteCursor.Align(16, 0);
			}
			if (num3 > 67108864)
			{
				throw new FormatException($"implausible block table size {num3}");
			}
			byte[] array2 = new byte[num3];
			Decompress(array, 0, array.Length, array2, 0, array2.Length, (int)(num4 & 0x3F), "block table");
			ByteCursor byteCursor2 = new ByteCursor(array2, 0, array2.Length, bigEndian: true);
			byteCursor2.Skip(16L);
			int num5 = byteCursor2.Count(10, "block");
			uint[,] array3 = new uint[num5, 2];
			ushort[] array4 = new ushort[num5];
			long num6 = 0L;
			SortedSet<int> sortedSet = new SortedSet<int>();
			for (int i = 0; i < num5; i++)
			{
				array3[i, 0] = byteCursor2.U32();
				array3[i, 1] = byteCursor2.U32();
				array4[i] = byteCursor2.U16();
				num6 += array3[i, 0];
				sortedSet.Add(array4[i] & 0x3F);
			}
			if (num6 > int.MaxValue)
			{
				throw new NotSupportedException("bundle contents larger than 2 GB");
			}
			byte[] array5 = new byte[num6];
			int num7 = 0;
			for (int j = 0; j < num5; j++)
			{
				if (array3[j, 1] > (uint)byteCursor.Remaining)
				{
					throw new FormatException($"block {j} runs past the end of the file");
				}
				int num8 = (int)array3[j, 1];
				int num9 = (int)array3[j, 0];
				Decompress(file, byteCursor.Position, num8, array5, num7, num9, array4[j] & 0x3F, "block " + j);
				byteCursor.Skip(num8);
				num7 += num9;
			}
			int num10 = byteCursor2.Count(21, "file");
			for (int k = 0; k < num10; k++)
			{
				long num11 = byteCursor2.I64();
				long num12 = byteCursor2.I64();
				uint flags = byteCursor2.U32();
				string text2 = byteCursor2.CString();
				if (num11 < 0 || num12 < 0 || num11 > num6 - num12)
				{
					throw new FormatException("file '" + text2 + "' lies outside the bundle data");
				}
				byte[] array6 = new byte[num12];
				Buffer.BlockCopy(array5, (int)num11, array6, 0, (int)num12);
				unityFsArchive.Nodes.Add(new Node
				{
					Path = text2,
					Flags = flags,
					Data = array6
				});
			}
			List<string> list = new List<string>();
			foreach (int item in sortedSet)
			{
				list.Add(CompressionName(item));
			}
			unityFsArchive.Description = string.Format("UnityFS {0}, Unity {1}, {2} block{3} ", unityFsArchive.FormatVersion, unityFsArchive.EngineVersion, num5, (num5 == 1) ? "" : "s") + string.Format("({0}), {1} KB in {2} file{3}", string.Join("+", list.ToArray()), num6 / 1024, unityFsArchive.Nodes.Count, (unityFsArchive.Nodes.Count == 1) ? "" : "s");
			return unityFsArchive;
		}

		internal byte[] Write()
		{
			long num = 0L;
			foreach (Node node in Nodes)
			{
				num += node.Data.Length;
			}
			if (num > uint.MaxValue)
			{
				throw new NotSupportedException("bundle contents too large for one block");
			}
			ByteWriter byteWriter = new ByteWriter(bigEndian: true);
			byteWriter.Zeros(16);
			byteWriter.I32(1);
			byteWriter.U32((uint)num);
			byteWriter.U32((uint)num);
			byteWriter.U16(64);
			byteWriter.I32(Nodes.Count);
			long num2 = 0L;
			foreach (Node node2 in Nodes)
			{
				byteWriter.I64(num2);
				byteWriter.I64(node2.Data.Length);
				byteWriter.U32(node2.Flags);
				byteWriter.CString(node2.Path);
				num2 += node2.Data.Length;
			}
			bool flag = UsesNewFlagLayout(EngineVersion);
			uint num3 = 64u;
			if (flag)
			{
				num3 |= ArchiveFlags & 0x200;
			}
			ByteWriter byteWriter2 = new ByteWriter(bigEndian: true, (int)Math.Min(2147483647L, num + byteWriter.Length + 256));
			byteWriter2.CString("UnityFS");
			byteWriter2.U32(FormatVersion);
			byteWriter2.CString(PlayerVersion);
			byteWriter2.CString(EngineVersion);
			int length = byteWriter2.Length;
			byteWriter2.I64(0L);
			byteWriter2.U32((uint)byteWriter.Length);
			byteWriter2.U32((uint)byteWriter.Length);
			byteWriter2.U32(num3);
			if (HeaderAligned)
			{
				byteWriter2.Align(16);
			}
			byte[] array = byteWriter.ToArray();
			byteWriter2.Bytes(array, 0, array.Length);
			if ((num3 & 0x200) != 0 && flag)
			{
				byteWriter2.Align(16);
			}
			foreach (Node node3 in Nodes)
			{
				byteWriter2.Bytes(node3.Data, 0, node3.Data.Length);
			}
			byteWriter2.PatchI64(length, byteWriter2.Length);
			return byteWriter2.ToArray();
		}

		private static void Decompress(byte[] src, int srcOffset, int srcLength, byte[] dst, int dstOffset, int dstLength, int kind, string what)
		{
			try
			{
				switch (kind)
				{
				case 0:
					if (srcLength != dstLength)
					{
						throw new FormatException($"stored size {srcLength} differs from size {dstLength}");
					}
					Buffer.BlockCopy(src, srcOffset, dst, dstOffset, dstLength);
					break;
				case 1:
					Lzma.Decode(src, srcOffset, srcLength, dst, dstOffset, dstLength);
					break;
				case 2:
				case 3:
					Lz4.Decode(src, srcOffset, srcLength, dst, dstOffset, dstLength);
					break;
				default:
					throw new NotSupportedException($"compression type {kind} ({CompressionName(kind)})");
				}
			}
			catch (FormatException ex)
			{
				throw new FormatException(what + ": " + ex.Message, ex);
			}
		}

		internal static string CompressionName(int kind)
		{
			return kind switch
			{
				0 => "uncompressed", 
				1 => "LZMA", 
				2 => "LZ4", 
				3 => "LZ4HC", 
				4 => "LZHAM", 
				_ => "type " + kind, 
			};
		}

		internal static bool UsesNewFlagLayout(string engineVersion)
		{
			int[] array = ParseVersion(engineVersion);
			if (array == null)
			{
				return false;
			}
			if (array[0] >= 2023)
			{
				return true;
			}
			if (array[0] == 2022)
			{
				return Compare(array, 2022, 1, 1) >= 0;
			}
			if (array[0] == 2021)
			{
				return Compare(array, 2021, 3, 2) >= 0;
			}
			if (array[0] == 2020)
			{
				return Compare(array, 2020, 3, 34) >= 0;
			}
			return false;
		}

		private static bool AtLeast(string engineVersion, int major, int minor, int patch)
		{
			int[] array = ParseVersion(engineVersion);
			if (array != null)
			{
				return Compare(array, major, minor, patch) >= 0;
			}
			return false;
		}

		private static int Compare(int[] v, int major, int minor, int patch)
		{
			if (v[0] != major)
			{
				return v[0].CompareTo(major);
			}
			if (v[1] != minor)
			{
				return v[1].CompareTo(minor);
			}
			return v[2].CompareTo(patch);
		}

		internal static int[] ParseVersion(string version)
		{
			if (string.IsNullOrEmpty(version))
			{
				return null;
			}
			int[] array = new int[3];
			int num = 0;
			int num2 = 0;
			bool flag = false;
			foreach (char c in version)
			{
				if (c >= '0' && c <= '9')
				{
					num2 = num2 * 10 + (c - 48);
					flag = true;
					if (num2 > 100000)
					{
						return null;
					}
					continue;
				}
				if (c != '.' || num >= 2)
				{
					break;
				}
				if (!flag)
				{
					return null;
				}
				array[num++] = num2;
				num2 = 0;
				flag = false;
			}
			if (!flag || num < 2)
			{
				return null;
			}
			array[num] = num2;
			return array;
		}
	}
}
