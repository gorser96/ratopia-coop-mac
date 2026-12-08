using UnityEngine;

namespace RatopiaCoop
{
    /// <summary>
    /// Runtime platform helpers.
    ///
    /// The mod is a portable netstandard2.1 assembly and Ratopia itself ships
    /// for both Windows and macOS. Only two optional convenience features are
    /// Windows-specific: the Win32 debug console and the raw
    /// GetAsyncKeyState hotkey poller. Everything else uses Unity APIs and
    /// works on both platforms.
    /// </summary>
    public static class PlatformUtil
    {
        public static bool IsWindows =>
            Application.platform == RuntimePlatform.WindowsPlayer ||
            Application.platform == RuntimePlatform.WindowsEditor;

        public static bool IsMacOS =>
            Application.platform == RuntimePlatform.OSXPlayer ||
            Application.platform == RuntimePlatform.OSXEditor;

        public static bool IsLinux =>
            Application.platform == RuntimePlatform.LinuxPlayer ||
            Application.platform == RuntimePlatform.LinuxEditor;
    }
}
