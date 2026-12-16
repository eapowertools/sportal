using System;
using System.Diagnostics;
using System.IO;

namespace sportal.Data
{
	public static class SportalFolder
	{
		private static string _workingDirectory;

		public static string WorkingDirectory
		{
			get
			{
				if (string.IsNullOrEmpty(_workingDirectory))
				{
					// When debugging, use the current directory (the project folder) so the
					// source users.json is picked up. Otherwise use the executable's folder on
					// every platform, so users.json, tenants.tdf and wwwroot are found no matter
					// which folder the app was launched from (Finder, a shortcut, a service, ...).
					// AppContext.BaseDirectory is the exe's folder, single-file publishes included.
					_workingDirectory = Debugger.IsAttached
						? Directory.GetCurrentDirectory()
						: AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
				}
				return _workingDirectory;
			}
		}
	}
}
