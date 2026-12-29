using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace KioskHardware.Simulator.Dsl
{
    public sealed class BuiltInScriptInfo
    {
        public string Name { get; }
        public string FilePath { get; }
        public string Content { get; }

        public BuiltInScriptInfo(string name, string filePath, string content)
        {
            Name = name;
            FilePath = filePath;
            Content = content;
        }
    }

    public static class KioskScenarioCatalog
    {
        public static string? FindScenariosDirectory()
        {
            var candidates = new List<string>
            {
                Path.Combine(Directory.GetCurrentDirectory(), "scenarios"),
                Path.Combine(AppContext.BaseDirectory, "scenarios")
            };

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 6 && dir != null; i++)
            {
                candidates.Add(Path.Combine(dir.FullName, "scenarios"));
                dir = dir.Parent;
            }

            foreach (var candidate in candidates)
            {
                if (Directory.Exists(candidate) && Directory.GetFiles(candidate, "*.kiosk").Length > 0)
                {
                    return candidate;
                }
            }

            return null;
        }

        public static IReadOnlyList<BuiltInScriptInfo> DiscoverBuiltInScripts()
        {
            var directory = FindScenariosDirectory();
            if (directory == null)
            {
                return Array.Empty<BuiltInScriptInfo>();
            }

            return Directory.GetFiles(directory, "*.kiosk")
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Select(path => new BuiltInScriptInfo(
                    Path.GetFileName(path),
                    path,
                    File.ReadAllText(path)))
                .ToArray();
        }
    }
}
