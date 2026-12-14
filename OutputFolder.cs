using System.Diagnostics;
using System.IO;
using System.Windows;

namespace ClipJoin;

internal static class OutputFolder
{
    public static void Open(Window owner, string path)
    {
        try
        {
            if (!Directory.Exists(path))
                throw new DirectoryNotFoundException($"输出目录不存在或无法访问。\n{path}");

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.GetFullPath(path),
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, ex.Message, "无法打开输出目录", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
