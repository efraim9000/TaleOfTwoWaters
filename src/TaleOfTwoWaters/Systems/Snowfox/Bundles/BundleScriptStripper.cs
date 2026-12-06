using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace TaleOfTwoWaters.SnowfoxParts.Bundles
{
	internal static class BundleScriptStripper
	{
		internal sealed class Outcome
		{
			internal byte[] Bundle;

			internal string Report;
		}

		internal static Outcome Strip(string path)
		{
			Stopwatch stopwatch = Stopwatch.StartNew();
			Outcome outcome = Strip(File.ReadAllBytes(path));
			outcome.Report += $" ({stopwatch.ElapsedMilliseconds} ms)";
			return outcome;
		}

		internal static Outcome Strip(byte[] file)
		{
			UnityFsArchive unityFsArchive = UnityFsArchive.Read(file);
			List<string> list = new List<string>();
			bool flag = false;
			foreach (UnityFsArchive.Node node in unityFsArchive.Nodes)
			{
				if (node.IsSerializedFile)
				{
					SerializedFileStripper.Result result;
					try
					{
						result = SerializedFileStripper.StripScripts(node.Data);
					}
					catch (FormatException ex)
					{
						throw new FormatException(node.Path + ": " + ex.Message, ex);
					}
					catch (NotSupportedException ex2)
					{
						throw new NotSupportedException(node.Path + ": " + ex2.Message, ex2);
					}
					list.Add(result.Describe());
					if (result.Output != null)
					{
						node.Data = result.Output;
						flag = true;
					}
				}
			}
			if (list.Count == 0)
			{
				list.Add("no serialized file inside");
			}
			return new Outcome
			{
				Bundle = (flag ? unityFsArchive.Write() : null),
				Report = unityFsArchive.Description + "; " + string.Join("; ", list.ToArray())
			};
		}
	}
}
