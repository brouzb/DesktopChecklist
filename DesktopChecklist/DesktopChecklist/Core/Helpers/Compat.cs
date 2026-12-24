using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace DesktopChecklist.Core.Helpers
{
    internal static class Compat
    {
        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);

        private const uint MOVEFILE_REPLACE_EXISTING = 0x1;
        private const uint MOVEFILE_COPY_ALLOWED = 0x2;

        public static long TickCount64 => unchecked((long)GetTickCount64());

        public static int ProcessId
        {
            get
            {
                using (var p = Process.GetCurrentProcess())
                    return p.Id;
            }
        }

        public static string ProcessPath
        {
            get
            {
                try
                {
                    using (var p = Process.GetCurrentProcess())
                    {
                        string mainModule = p.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(mainModule))
                            return mainModule;
                    }
                }
                catch { }

                return Assembly.GetEntryAssembly()?.Location ?? string.Empty;
            }
        }

        public static int Clamp(int value, int min, int max)
            => value < min ? min : (value > max ? max : value);

        public static double Clamp(double value, double min, double max)
            => value < min ? min : (value > max ? max : value);

        public static byte Clamp(byte value, byte min, byte max)
            => value < min ? min : (value > max ? max : value);

        public static void MoveOverwrite(string sourceFileName, string destFileName)
        {
            if (!MoveFileExW(sourceFileName, destFileName, MOVEFILE_REPLACE_EXISTING | MOVEFILE_COPY_ALLOWED))
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException(
                    $"Failed to move '{sourceFileName}' to '{destFileName}' (Win32 error {err}).",
                    Marshal.GetHRForLastWin32Error());
            }
        }

        public static Dictionary<TKey, TValue> CopyDictionary<TKey, TValue>(
            IReadOnlyDictionary<TKey, TValue> source,
            IEqualityComparer<TKey> comparer = null)
        {
            var dict = comparer != null
                ? new Dictionary<TKey, TValue>(source?.Count ?? 0, comparer)
                : new Dictionary<TKey, TValue>(source?.Count ?? 0);
            if (source != null)
            {
                foreach (var kv in source)
                    dict[kv.Key] = kv.Value;
            }
            return dict;
        }

        public static Task WriteAllTextAsync(string path, string contents, Encoding encoding)
            => Task.Run(() => File.WriteAllText(path, contents, encoding));

        public static Task WriteAllTextAsync(string path, string contents)
            => Task.Run(() => File.WriteAllText(path, contents, new UTF8Encoding(false)));

        public static Task<string> ReadAllTextAsync(string path)
            => Task.Run(() => File.ReadAllText(path));
    }
}