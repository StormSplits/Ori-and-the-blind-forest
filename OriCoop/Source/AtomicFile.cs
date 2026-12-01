using System;
using System.IO;

namespace OriCoop
{
    internal static class AtomicFile
    {
        public static void Write(string path, byte[] bytes)
        {
            string pending = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush();
                }
                if (File.Exists(path)) File.Replace(pending, path, path + ".previous");
                else File.Move(pending, path);
            }
            finally
            {
                if (File.Exists(pending)) File.Delete(pending);
            }
        }
    }
}
