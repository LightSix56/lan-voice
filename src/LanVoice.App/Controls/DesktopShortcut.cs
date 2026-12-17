using System.IO;
using System.Reflection;

namespace LanVoice.App.Controls;

/// <summary>
/// Automatically creates a Desktop shortcut (LanVoice.lnk) on first launch of the real executable,
/// without touching anything during unit tests or if the shortcut already exists.
/// </summary>
public static class DesktopShortcut
{
    public static bool EnsureCreated(string? desktopDirectory = null, string? targetExePath = null)
    {
        try
        {
            string? exePath = targetExePath ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return false;

            string fileName = Path.GetFileName(exePath);
            if (!string.Equals(fileName, "LanVoice.exe", StringComparison.OrdinalIgnoreCase))
                return false;

            string desktop = desktopDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
                return false;

            string shortcutPath = Path.Combine(desktop, "LanVoice.lnk");
            if (File.Exists(shortcutPath))
                return false;

            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
                return false;

            object? shell = Activator.CreateInstance(shellType);
            if (shell == null)
                return false;

            try
            {
                object? shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    BindingFlags.InvokeMethod,
                    null,
                    shell,
                    [shortcutPath]);

                if (shortcut == null)
                    return false;

                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, [exePath]);
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, [Path.GetDirectoryName(exePath) ?? ""]);
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, [$"{exePath},0"]);
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, ["LanVoice — голосовой чат и трансляции"]);
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                return true;
            }
            finally
            {
                if (System.Runtime.InteropServices.Marshal.IsComObject(shell))
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
            }
        }
        catch
        {
            return false;
        }
    }
}
