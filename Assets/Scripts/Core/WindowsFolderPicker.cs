using System;
using System.Runtime.InteropServices;

namespace AgaViewer.Core
{
    /// <summary>
    /// Native Windows folder browser dialog using Win32 shell32.dll (SHBrowseForFolderW)
    /// with full Unicode support (e.g. Japanese folder names) and zero external dependencies.
    /// </summary>
    public static class WindowsFolderPicker
    {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        private const uint BIF_RETURNONLYFSDIRS = 0x0001;
        private const uint BIF_NEWDIALOGSTYLE = 0x0040;
        private const uint BIF_EDITBOX = 0x0010;
        private const int MAX_PATH = 260;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BROWSEINFOW
        {
            public IntPtr hwndOwner;
            public IntPtr pidlRoot;
            public IntPtr pszDisplayName;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpszTitle;
            public uint ulFlags;
            public IntPtr lpfn;
            public IntPtr lParam;
            public int iImage;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHBrowseForFolderW(ref BROWSEINFOW lpbi);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SHGetPathFromIDListW(IntPtr pidl, IntPtr pszPath);

        [DllImport("ole32.dll")]
        private static extern void CoTaskMemFree(IntPtr pv);

        [DllImport("user32.dll")]
        private static extern IntPtr GetActiveWindow();

        public static string PickFolder(string title = "Select Alice Gear Aegis Asset Cache Folder")
        {
            IntPtr displayBuf = IntPtr.Zero;
            IntPtr pathBuf = IntPtr.Zero;
            IntPtr pidl = IntPtr.Zero;
            try
            {
                displayBuf = Marshal.AllocHGlobal(MAX_PATH * 2);
                pathBuf = Marshal.AllocHGlobal(MAX_PATH * 2);

                var bi = new BROWSEINFOW
                {
                    hwndOwner = GetActiveWindow(),
                    pidlRoot = IntPtr.Zero,
                    pszDisplayName = displayBuf,
                    lpszTitle = title,
                    ulFlags = BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE | BIF_EDITBOX,
                    lpfn = IntPtr.Zero,
                    lParam = IntPtr.Zero,
                    iImage = 0
                };

                pidl = SHBrowseForFolderW(ref bi);
                if (pidl == IntPtr.Zero)
                    return null;

                if (SHGetPathFromIDListW(pidl, pathBuf))
                {
                    string result = Marshal.PtrToStringUni(pathBuf);
                    return string.IsNullOrWhiteSpace(result) ? null : result.Trim();
                }
                return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (pidl != IntPtr.Zero) CoTaskMemFree(pidl);
                if (displayBuf != IntPtr.Zero) Marshal.FreeHGlobal(displayBuf);
                if (pathBuf != IntPtr.Zero) Marshal.FreeHGlobal(pathBuf);
            }
        }
#else
        public static string PickFolder(string title = "Select Asset Folder") => null;
#endif
    }
}
