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
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OPENFILENAMEW
        {
            public int lStructSize;
            public IntPtr hwndOwner;
            public IntPtr hInstance;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpstrFilter;
            public IntPtr lpstrCustomFilter;
            public int nMaxCustFilter;
            public int nFilterIndex;
            public IntPtr lpstrFile;
            public int nMaxFile;
            public IntPtr lpstrFileTitle;
            public int nMaxFileTitle;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpstrInitialDir;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpstrTitle;
            public int Flags;
            public short nFileOffset;
            public short nFileExtension;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpstrDefExt;
            public IntPtr lCustData;
            public IntPtr lpfnHook;
            public IntPtr lpTemplateName;
            public IntPtr pvReserved;
            public int dwReserved;
            public int FlagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSaveFileNameW(ref OPENFILENAMEW ofn);

        public static string PickSaveFile(string title, string defaultFileName, string defaultExt, string filter, string initialDir = null)
        {
            const int maxChars = 1024;
            const int OFN_OVERWRITEPROMPT = 0x00000002;
            const int OFN_PATHMUSTEXIST = 0x00000800;
            const int OFN_NOCHANGEDIR = 0x00000008;

            IntPtr fileBuf = IntPtr.Zero;
            try
            {
                fileBuf = Marshal.AllocHGlobal(maxChars * 2);
                byte[] zero = new byte[maxChars * 2];
                Marshal.Copy(zero, 0, fileBuf, zero.Length);

                if (!string.IsNullOrEmpty(defaultFileName))
                {
                    char[] chars = defaultFileName.ToCharArray();
                    int copyLen = Math.Min(chars.Length, maxChars - 1);
                    Marshal.Copy(chars, 0, fileBuf, copyLen);
                }

                var ofn = new OPENFILENAMEW
                {
                    lStructSize = Marshal.SizeOf(typeof(OPENFILENAMEW)),
                    hwndOwner = GetActiveWindow(),
                    lpstrFilter = filter,
                    nFilterIndex = 1,
                    lpstrFile = fileBuf,
                    nMaxFile = maxChars,
                    lpstrInitialDir = initialDir,
                    lpstrTitle = title,
                    lpstrDefExt = defaultExt,
                    Flags = OFN_OVERWRITEPROMPT | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR
                };

                if (GetSaveFileNameW(ref ofn))
                {
                    string res = Marshal.PtrToStringUni(fileBuf);
                    return string.IsNullOrWhiteSpace(res) ? null : res.Trim();
                }
                return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (fileBuf != IntPtr.Zero) Marshal.FreeHGlobal(fileBuf);
            }
        }

        public static void OpenFolderInExplorer(string folderPath)
        {
            if (string.IsNullOrEmpty(folderPath)) return;
            try
            {
                System.Diagnostics.Process.Start("explorer.exe", "\"" + folderPath + "\"");
            }
            catch { }
        }
#else
        public static string PickFolder(string title = "Select Asset Folder") => null;
        public static string PickSaveFile(string title, string defaultFileName, string defaultExt, string filter, string initialDir = null) => null;
        public static void OpenFolderInExplorer(string folderPath) { }
#endif
    }
}
