using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace sportal.EmbeddedBlazorContentHelpers
{
	public static class EmbeddedBlazorContentConst
	{
		public const string RequestPath = "~/EmbeddedBlazorFile";
	}

	public class EmbeddedBlazorContentManager
	{
		private object syncObj = new object();

		private Dictionary<Assembly, EmbeddedBlazorContentFileInfo[]> dic =
			new Dictionary<Assembly, EmbeddedBlazorContentFileInfo[]>();

		public static EmbeddedBlazorContentManager Instance { get; } = new EmbeddedBlazorContentManager();


		private IEnumerable<EmbeddedBlazorContentFileInfo> LoadFiles(Assembly assembly)
		{
			var lastModified = DateTimeOffset.UtcNow;

			// Assembly.Location is always empty in a single-file app, so look for the assembly's .dll next to the app
			// instead, and fall back to the app's own executable (which holds the assembly when it's single-file).
			string assemblyPath = Path.Combine(AppContext.BaseDirectory, assembly.GetName().Name + ".dll");
			string timestampPath = File.Exists(assemblyPath) ? assemblyPath : Environment.ProcessPath;

			if (!string.IsNullOrEmpty(timestampPath))
			{
				try
				{
					lastModified = File.GetLastWriteTimeUtc(timestampPath);
				}
				catch (IOException)
				{
				}
				catch (UnauthorizedAccessException)
				{
				}
			}

			foreach (var resourceName in assembly.GetManifestResourceNames())
			{
				var parts = resourceName.Split(":");
				if (parts.Length < 3)
				{
					continue;
				}

				if (!string.Equals("blazor", parts[0]))
				{
					continue;
				}

				var type = EmbeddedBlazorContentFileType.None;

				switch (parts[1])
				{
					case "js":
						type = EmbeddedBlazorContentFileType.Js;
						break;
					case "css":
						type = EmbeddedBlazorContentFileType.Css;
						break;
				}

				var fileInfo =
					new EmbeddedBlazorContentFileInfo(assembly, resourceName, "/" + parts[2].Replace("\\", "/"),
						lastModified, type);
				yield return fileInfo;
			}
		}

		public IEnumerable<EmbeddedBlazorContentFileInfo> GetAllFiles()
		{
			return dic.SelectMany(i => i.Value);
		}

		public IEnumerable<EmbeddedBlazorContentFileInfo> GetFiles(Assembly assembly)
		{
			lock (syncObj)
			{
				EmbeddedBlazorContentFileInfo[] value;
				if (!this.dic.TryGetValue(assembly, out value))
				{
					value = LoadFiles(assembly).ToArray();
					dic.Add(assembly, value);
				}


				return value;
			}
		}
	}
}
