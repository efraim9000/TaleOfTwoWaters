using System;
using System.Collections.Generic;

namespace TaleOfTwoWaters.SnowfoxParts.Bundles
{
	internal static class SerializedFileStripper
	{
		internal sealed class Result
		{
			internal byte[] Output;

			internal uint FormatVersion;

			internal string UnityVersion;

			internal bool HasTypeTrees;

			internal int Types;

			internal int Objects;

			internal int ScriptTypesRemoved;

			internal int ScriptObjectsRemoved;

			internal int ComponentLinksRemoved;

			internal int GameObjectsEdited;

			internal int PreloadEntriesCleared;

			internal string Describe()
			{
				if (HasTypeTrees)
				{
					return $"serialized file {FormatVersion} with type trees (Unity reads these without the script check; nothing removed)";
				}
				if (Output == null)
				{
					return $"serialized file {FormatVersion}: {Objects} objects, no script components";
				}
				return $"serialized file {FormatVersion}: removed {ScriptObjectsRemoved} script components of {ScriptTypesRemoved} script types " + $"(of {Objects} objects); unlinked them from {GameObjectsEdited} GameObjects ({ComponentLinksRemoved} links), " + $"cleared {PreloadEntriesCleared} preload entries";
			}
		}

		private sealed class TypeEntry
		{
			internal int ClassId;

			internal int Start;

			internal int End;
		}

		private sealed class ObjectEntry
		{
			internal long PathId;

			internal long ByteStart;

			internal uint ByteSize;

			internal int TypeIndex;

			internal byte[] Data;
		}

		internal const int ClassGameObject = 1;

		internal const int ClassMonoBehaviour = 114;

		internal const int ClassAssetBundle = 142;

		internal static Result StripScripts(byte[] file)
		{
			Result result = new Result();
			ByteCursor byteCursor = new ByteCursor(file, 0, file.Length, bigEndian: true);
			long num = byteCursor.U32();
			long num2 = byteCursor.U32();
			uint num3 = byteCursor.U32();
			long num4 = byteCursor.U32();
			result.FormatVersion = num3;
			if (num3 < 17 || num3 > 22)
			{
				throw new NotSupportedException($"serialized file format {num3} (only 17 to 22 are handled)");
			}
			byte b = byteCursor.U8();
			byte[] source = byteCursor.Bytes(3);
			long value = 0L;
			if (num3 >= 22)
			{
				num = byteCursor.U32();
				num2 = byteCursor.I64();
				num4 = byteCursor.I64();
				value = byteCursor.I64();
			}
			if (b != 0)
			{
				throw new NotSupportedException("big-endian serialized file");
			}
			if (num2 != file.Length)
			{
				throw new FormatException($"serialized file header says {num2} bytes, the file has {file.Length}");
			}
			int position = byteCursor.Position;
			if (num > file.Length - position || num4 > file.Length || num4 < position + num)
			{
				throw new FormatException("serialized file header sizes don't fit the file");
			}
			ByteCursor byteCursor2 = new ByteCursor(file, position, (int)num, bigEndian: false);
			result.UnityVersion = byteCursor2.CString();
			int value2 = byteCursor2.I32();
			result.HasTypeTrees = byteCursor2.Bool();
			if (result.HasTypeTrees)
			{
				return result;
			}
			int num5 = byteCursor2.Count(23, "type");
			List<TypeEntry> list = new List<TypeEntry>(num5);
			for (int i = 0; i < num5; i++)
			{
				TypeEntry typeEntry = new TypeEntry
				{
					Start = byteCursor2.Position
				};
				typeEntry.ClassId = byteCursor2.I32();
				byteCursor2.U8();
				byteCursor2.I16();
				if (typeEntry.ClassId == 114)
				{
					byteCursor2.Skip(16L);
				}
				byteCursor2.Skip(16L);
				typeEntry.End = byteCursor2.Position;
				list.Add(typeEntry);
			}
			result.Types = list.Count;
			int num6 = byteCursor2.Count(20, "object");
			List<ObjectEntry> list2 = new List<ObjectEntry>(num6);
			for (int j = 0; j < num6; j++)
			{
				byteCursor2.Align(4, 0);
				ObjectEntry objectEntry = new ObjectEntry
				{
					PathId = byteCursor2.I64(),
					ByteStart = ((num3 >= 22) ? byteCursor2.I64() : byteCursor2.U32()),
					ByteSize = byteCursor2.U32(),
					TypeIndex = byteCursor2.I32()
				};
				if (objectEntry.TypeIndex < 0 || objectEntry.TypeIndex >= list.Count)
				{
					throw new FormatException($"object {objectEntry.PathId} has type index {objectEntry.TypeIndex} of {list.Count}");
				}
				long num7 = num4 + objectEntry.ByteStart;
				if (objectEntry.ByteStart < 0 || num7 > file.Length - objectEntry.ByteSize)
				{
					throw new FormatException($"object {objectEntry.PathId} lies outside the file");
				}
				list2.Add(objectEntry);
			}
			result.Objects = list2.Count;
			int num8 = byteCursor2.Count(12, "script");
			for (int k = 0; k < num8; k++)
			{
				byteCursor2.I32();
				byteCursor2.Align(4, 0);
				byteCursor2.I64();
			}
			int position2 = byteCursor2.Position;
			int num9 = byteCursor2.Count(22, "external file");
			for (int l = 0; l < num9; l++)
			{
				byteCursor2.CString();
				byteCursor2.Skip(16L);
				byteCursor2.I32();
				byteCursor2.CString();
			}
			int position3 = byteCursor2.Position;
			if (num3 >= 20)
			{
				int num10 = byteCursor2.Count(23, "reference type");
				for (int m = 0; m < num10; m++)
				{
					int num11 = byteCursor2.I32();
					byteCursor2.U8();
					if (byteCursor2.I16() >= 0 || num11 == 114)
					{
						byteCursor2.Skip(16L);
					}
					byteCursor2.Skip(16L);
				}
			}
			int position4 = byteCursor2.Position;
			byteCursor2.CString();
			int position5 = byteCursor2.Position;
			if (byteCursor2.Position != byteCursor2.End)
			{
				throw new FormatException($"metadata ends at byte {byteCursor2.Position}, header says {byteCursor2.End}");
			}
			int[] array = new int[list.Count];
			List<TypeEntry> list3 = new List<TypeEntry>();
			for (int n = 0; n < list.Count; n++)
			{
				if (list[n].ClassId == 114)
				{
					array[n] = -1;
					result.ScriptTypesRemoved++;
				}
				else
				{
					array[n] = list3.Count;
					list3.Add(list[n]);
				}
			}
			if (result.ScriptTypesRemoved == 0)
			{
				return result;
			}
			HashSet<long> hashSet = new HashSet<long>();
			foreach (ObjectEntry item in list2)
			{
				if (array[item.TypeIndex] < 0)
				{
					hashSet.Add(item.PathId);
				}
			}
			result.ScriptObjectsRemoved = hashSet.Count;
			List<ObjectEntry> list4 = new List<ObjectEntry>();
			foreach (ObjectEntry item2 in list2)
			{
				if (array[item2.TypeIndex] < 0)
				{
					continue;
				}
				item2.Data = new byte[item2.ByteSize];
				Buffer.BlockCopy(file, (int)(num4 + item2.ByteStart), item2.Data, 0, (int)item2.ByteSize);
				switch (list[item2.TypeIndex].ClassId)
				{
				case 1:
				{
					int linksRemoved = 0;
					item2.Data = RemoveComponents(item2.Data, hashSet, ref linksRemoved);
					if (linksRemoved > 0)
					{
						result.GameObjectsEdited++;
						result.ComponentLinksRemoved += linksRemoved;
					}
					break;
				}
				case 142:
					result.PreloadEntriesCleared += ClearPreloadEntries(item2.Data, hashSet);
					break;
				}
				list4.Add(item2);
			}
			ByteWriter byteWriter = new ByteWriter(bigEndian: false, file.Length + 64);
			byteWriter.Zeros(position);
			byteWriter.CString(result.UnityVersion);
			byteWriter.I32(value2);
			byteWriter.U8(0);
			byteWriter.I32(list3.Count);
			foreach (TypeEntry item3 in list3)
			{
				byteWriter.Bytes(file, item3.Start, item3.End - item3.Start);
			}
			byteWriter.I32(list4.Count);
			long num12 = 0L;
			long[] array2 = new long[list4.Count];
			for (int num13 = 0; num13 < list4.Count; num13++)
			{
				num12 = (array2[num13] = (num12 + 7) & -8) + list4[num13].Data.Length;
				byteWriter.Align(4);
				byteWriter.I64(list4[num13].PathId);
				if (num3 >= 22)
				{
					byteWriter.I64(array2[num13]);
				}
				else
				{
					byteWriter.U32(checked((uint)array2[num13]));
				}
				byteWriter.U32((uint)list4[num13].Data.Length);
				byteWriter.I32(array[list4[num13].TypeIndex]);
			}
			byteWriter.I32(0);
			byteWriter.Bytes(file, position2, position3 - position2);
			if (num3 >= 20)
			{
				byteWriter.I32(0);
			}
			byteWriter.Bytes(file, position4, position5 - position4);
			long num14 = byteWriter.Length - position;
			byteWriter.Align(16);
			long num15 = byteWriter.Length;
			for (int num16 = 0; num16 < list4.Count; num16++)
			{
				byteWriter.Zeros((int)(num15 + array2[num16] - byteWriter.Length));
				byteWriter.Bytes(list4[num16].Data, 0, list4[num16].Data.Length);
			}
			long num17 = byteWriter.Length;
			byte[] array3 = byteWriter.ToArray();
			ByteWriter byteWriter2 = new ByteWriter(bigEndian: true, position);
			checked
			{
				if (num3 >= 22)
				{
					byteWriter2.U32(0u);
					byteWriter2.U32(0u);
					byteWriter2.U32(num3);
					byteWriter2.U32(0u);
					byteWriter2.U8(b);
					byteWriter2.Bytes(source, 0, 3);
					byteWriter2.U32((uint)num14);
					byteWriter2.I64(num17);
					byteWriter2.I64(num15);
					byteWriter2.I64(value);
				}
				else
				{
					byteWriter2.U32((uint)num14);
					byteWriter2.U32((uint)num17);
					byteWriter2.U32(num3);
					byteWriter2.U32((uint)num15);
					byteWriter2.U8(b);
					byteWriter2.Bytes(source, 0, 3);
				}
				byte[] array4 = byteWriter2.ToArray();
				if (array4.Length != position)
				{
					throw new InvalidOperationException("header size changed");
				}
				Buffer.BlockCopy(array4, 0, array3, 0, position);
				result.Output = array3;
				return result;
			}
		}

		internal static byte[] RemoveComponents(byte[] data, HashSet<long> removed, ref int linksRemoved)
		{
			ByteCursor byteCursor = new ByteCursor(data, 0, data.Length, bigEndian: false);
			int num = byteCursor.Count(12, "component");
			List<KeyValuePair<int, long>> list = new List<KeyValuePair<int, long>>(num);
			int num2 = 0;
			for (int i = 0; i < num; i++)
			{
				int num3 = byteCursor.I32();
				long num4 = byteCursor.I64();
				if (num3 == 0 && removed.Contains(num4))
				{
					num2++;
				}
				else
				{
					list.Add(new KeyValuePair<int, long>(num3, num4));
				}
			}
			if (num2 == 0)
			{
				return data;
			}
			linksRemoved += num2;
			ByteWriter byteWriter = new ByteWriter(bigEndian: false, data.Length);
			byteWriter.I32(list.Count);
			foreach (KeyValuePair<int, long> item in list)
			{
				byteWriter.I32(item.Key);
				byteWriter.I64(item.Value);
			}
			byteWriter.Bytes(data, byteCursor.Position, data.Length - byteCursor.Position);
			return byteWriter.ToArray();
		}

		internal static int ClearPreloadEntries(byte[] data, HashSet<long> removed)
		{
			ByteCursor byteCursor = new ByteCursor(data, 0, data.Length, bigEndian: false);
			int num = byteCursor.Count(1, "name byte");
			byteCursor.Skip(num);
			byteCursor.Align(4, 0);
			int num2 = byteCursor.Count(12, "preload entry");
			int num3 = 0;
			for (int i = 0; i < num2; i++)
			{
				int position = byteCursor.Position;
				int num4 = byteCursor.I32();
				long item = byteCursor.I64();
				if (num4 == 0 && removed.Contains(item))
				{
					Array.Clear(data, position, 12);
					num3++;
				}
			}
			return num3;
		}
	}
}
