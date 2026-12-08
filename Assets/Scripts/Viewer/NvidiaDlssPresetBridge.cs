using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AgaViewer.Core;

namespace AgaViewer.Viewer
{
    /// <summary>
    /// Official NVIDIA DLSS Super Resolution / DLAA Render Presets matching
    /// NVSDK_NGX_DLSS_Hint_Render_Preset (nvsdk_ngx_defs.h) and
    /// EValues_NGX_DLSS_SR_OVERRIDE_RENDER_PRESET_SELECTION (NvApiDriverSettings.h).
    /// </summary>
    public enum DlssRenderPreset : uint
    {
        Default = 0u,
        PresetE = 5u,          // Legacy CNN (DLSS 3.7)
        PresetF = 6u,          // Legacy CNN (old DLAA / Ultra Perf default)
        PresetJ = 10u,         // Transformer Gen 1 (DLSS 4)
        PresetK = 11u,         // Transformer Gen 1 (DLSS 4 default for DLAA / Quality / Balanced)
        PresetL = 12u,         // Transformer Gen 2 (DLSS 4.5 Ultra Performance)
        PresetM = 13u,         // Transformer Gen 2 (DLSS 4.5 Performance)
        PresetN = 14u,         // SDK v310.x+ Reserved / Experimental
        PresetO = 15u,         // SDK v310.x+ Reserved / Experimental
        Latest  = 0x00FFFFFFu  // NVIDIA Recommended / Latest active model
    }

    public static class DlssRenderPresetInfo
    {
        public static string GetShortLabel(DlssRenderPreset preset)
        {
            switch (preset)
            {
                case DlssRenderPreset.Default: return "Default";
                case DlssRenderPreset.Latest:  return "Latest";
                case DlssRenderPreset.PresetE: return "E";
                case DlssRenderPreset.PresetF: return "F";
                case DlssRenderPreset.PresetJ: return "J";
                case DlssRenderPreset.PresetK: return "K";
                case DlssRenderPreset.PresetL: return "L";
                case DlssRenderPreset.PresetM: return "M";
                case DlssRenderPreset.PresetN: return "N";
                case DlssRenderPreset.PresetO: return "O";
                default: return preset.ToString();
            }
        }

        public static string GetDescription(DlssRenderPreset preset)
        {
            switch (preset)
            {
                case DlssRenderPreset.Default: return "Driver / NGX Default";
                case DlssRenderPreset.Latest:  return "Latest (NVIDIA Recommended)";
                case DlssRenderPreset.PresetE: return "Preset E (CNN Legacy)";
                case DlssRenderPreset.PresetF: return "Preset F (CNN Legacy DLAA)";
                case DlssRenderPreset.PresetJ: return "Preset J (Transformer Gen 1)";
                case DlssRenderPreset.PresetK: return "Preset K (DLSS 4 Transformer · DLAA/Quality)";
                case DlssRenderPreset.PresetL: return "Preset L (DLSS 4.5 Transformer · Ultra Perf)";
                case DlssRenderPreset.PresetM: return "Preset M (DLSS 4.5 Transformer · Performance)";
                case DlssRenderPreset.PresetN: return "Preset N (SDK Reserved)";
                case DlssRenderPreset.PresetO: return "Preset O (SDK Reserved)";
                default: return preset.ToString();
            }
        }
    }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
    /// <summary>
    /// Applies NVIDIA DLSS/DLAA Render Preset overrides (Presets E, F, J, K, L, M, N, O, Latest)
    /// to the current executable's NVIDIA Driver Settings (DRS) profile via nvapi64.dll.
    /// Unity 2022.3's NVUnityPlugin.dll does not expose NGX render-preset hints in C#,
    /// so configuring NGX_DLSS_SR_OVERRIDE (0x10E41E01) + NGX_DLSS_SR_OVERRIDE_RENDER_PRESET_SELECTION
    /// (0x10E41DF3) via NvAPI DRS and recreating the DLSSContext lets nvngx_dlss.dll pick up the
    /// exact neural network preset immediately at runtime.
    /// </summary>
    internal static class NvidiaDlssPresetBridge
    {
        private const uint NGX_DLSS_SR_OVERRIDE_ID = 0x10E41E01u;
        private const uint NGX_DLSS_SR_OVERRIDE_RENDER_PRESET_SELECTION_ID = 0x10E41DF3u;
        private const uint NGX_DLSS_SR_OVERRIDE_ON = 1u;

        // NvAPI query interface IDs (official nvapi64.dll)
        private const uint ID_Initialize = 0x0150E828u;
        private const uint ID_DRS_CreateSession = 0x0694D52Eu;
        private const uint ID_DRS_DestroySession = 0xDAD9CFF8u;
        private const uint ID_DRS_LoadSettings = 0x375DBD6Bu;
        private const uint ID_DRS_SaveSettings = 0xFCBC7E14u;
        private const uint ID_DRS_FindApplicationByName = 0xEEE566B2u;
        private const uint ID_DRS_FindProfileByName = 0x7E4A9A0Bu;
        private const uint ID_DRS_CreateProfile = 0xCC176068u;
        private const uint ID_DRS_CreateApplication = 0x4347A9DEu;
        private const uint ID_DRS_SetSetting = 0x577DD202u;
        private const uint ID_DRS_DeleteProfileSetting = 0xE4A26362u;

        private const int NVAPI_OK = 0;

        // Exact byte sizes for #pragma pack(push, 4) structs from official NVIDIA nvapi.h
        private const int UNICODE_STR_BYTES = 2048 * 2; // NvAPI_UnicodeString = NvU16[2048]
        private const int SIZE_NVDRS_PROFILE_V1 = 4116;
        private const int SIZE_NVDRS_APPLICATION_V1 = 12296;
        private const int SIZE_NVDRS_SETTING_V1 = 12320;

        private const uint VER_NVDRS_PROFILE_V1 = SIZE_NVDRS_PROFILE_V1 | (1u << 16);
        private const uint VER_NVDRS_APPLICATION_V1 = SIZE_NVDRS_APPLICATION_V1 | (1u << 16);
        private const uint VER_NVDRS_SETTING_V1 = SIZE_NVDRS_SETTING_V1 | (1u << 16);

        private const string FallbackProfileName = "AgaViewer";

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr QueryInterfaceDelegate(uint id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int InitializeDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DrsCreateSessionDelegate(out IntPtr hSession);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DrsDestroySessionDelegate(IntPtr hSession);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DrsLoadSettingsDelegate(IntPtr hSession);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DrsSaveSettingsDelegate(IntPtr hSession);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DrsFindApplicationByNameDelegate(IntPtr hSession, IntPtr appName, out IntPtr hProfile, IntPtr pApplication);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DrsFindProfileByNameDelegate(IntPtr hSession, IntPtr profileName, out IntPtr hProfile);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DrsCreateProfileDelegate(IntPtr hSession, IntPtr pProfileInfo, out IntPtr hProfile);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DrsCreateApplicationDelegate(IntPtr hSession, IntPtr hProfile, IntPtr pApplication);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DrsSetSettingDelegate(IntPtr hSession, IntPtr hProfile, IntPtr pSetting);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DrsDeleteProfileSettingDelegate(IntPtr hSession, IntPtr hProfile, uint settingId);

        private static bool _probed;
        private static bool _available;

        private static InitializeDelegate _nvInit;
        private static DrsCreateSessionDelegate _drsCreateSession;
        private static DrsDestroySessionDelegate _drsDestroySession;
        private static DrsLoadSettingsDelegate _drsLoadSettings;
        private static DrsSaveSettingsDelegate _drsSaveSettings;
        private static DrsFindApplicationByNameDelegate _drsFindAppByName;
        private static DrsFindProfileByNameDelegate _drsFindProfileByName;
        private static DrsCreateProfileDelegate _drsCreateProfile;
        private static DrsCreateApplicationDelegate _drsCreateApp;
        private static DrsSetSettingDelegate _drsSetSetting;
        private static DrsDeleteProfileSettingDelegate _drsDeleteSetting;

        public static bool IsAvailable
        {
            get
            {
                EnsureInitialized();
                return _available;
            }
        }

        private static void EnsureInitialized()
        {
            if (_probed) return;
            _probed = true;
            _available = false;

            try
            {
                if (IntPtr.Size != 8) return; // nvapi64.dll is 64-bit Windows only

                IntPtr mod = LoadLibrary("nvapi64.dll");
                if (mod == IntPtr.Zero) return;

                IntPtr qiPtr = GetProcAddress(mod, "nvapi_QueryInterface");
                if (qiPtr == IntPtr.Zero) return;

                var qi = Marshal.GetDelegateForFunctionPointer<QueryInterfaceDelegate>(qiPtr);

                _nvInit = Resolve<InitializeDelegate>(qi, ID_Initialize);
                _drsCreateSession = Resolve<DrsCreateSessionDelegate>(qi, ID_DRS_CreateSession);
                _drsDestroySession = Resolve<DrsDestroySessionDelegate>(qi, ID_DRS_DestroySession);
                _drsLoadSettings = Resolve<DrsLoadSettingsDelegate>(qi, ID_DRS_LoadSettings);
                _drsSaveSettings = Resolve<DrsSaveSettingsDelegate>(qi, ID_DRS_SaveSettings);
                _drsFindAppByName = Resolve<DrsFindApplicationByNameDelegate>(qi, ID_DRS_FindApplicationByName);
                _drsFindProfileByName = Resolve<DrsFindProfileByNameDelegate>(qi, ID_DRS_FindProfileByName);
                _drsCreateProfile = Resolve<DrsCreateProfileDelegate>(qi, ID_DRS_CreateProfile);
                _drsCreateApp = Resolve<DrsCreateApplicationDelegate>(qi, ID_DRS_CreateApplication);
                _drsSetSetting = Resolve<DrsSetSettingDelegate>(qi, ID_DRS_SetSetting);
                _drsDeleteSetting = Resolve<DrsDeleteProfileSettingDelegate>(qi, ID_DRS_DeleteProfileSetting);

                if (_nvInit == null || _drsCreateSession == null || _drsDestroySession == null ||
                    _drsLoadSettings == null || _drsSaveSettings == null || _drsFindAppByName == null ||
                    _drsFindProfileByName == null || _drsCreateProfile == null || _drsCreateApp == null ||
                    _drsSetSetting == null || _drsDeleteSetting == null)
                {
                    return;
                }

                if (_nvInit() == NVAPI_OK)
                    _available = true;
            }
            catch (Exception ex)
            {
                AgaDebugLog.Warn("DLAA", $"NvAPI DRS init failed: {ex.Message}");
                _available = false;
            }
        }

        private static T Resolve<T>(QueryInterfaceDelegate qi, uint id) where T : class
        {
            IntPtr p = qi(id);
            return p != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<T>(p) : null;
        }

        public static bool ApplyPreset(DlssRenderPreset preset, out string statusDetail)
        {
            statusDetail = string.Empty;
            EnsureInitialized();
            if (!_available)
            {
                statusDetail = "NvAPI unavailable";
                return false;
            }

            string exeName = GetCurrentExecutableName();
            if (string.IsNullOrEmpty(exeName))
            {
                statusDetail = "Unknown executable";
                return false;
            }

            IntPtr hSession = IntPtr.Zero;
            try
            {
                int st = _drsCreateSession(out hSession);
                if (st != NVAPI_OK || hSession == IntPtr.Zero)
                {
                    statusDetail = $"DRS session error ({st})";
                    return false;
                }

                st = _drsLoadSettings(hSession);
                if (st != NVAPI_OK)
                {
                    statusDetail = $"DRS load error ({st})";
                    return false;
                }

                IntPtr hProfile = FindOrCreateProfile(hSession, exeName, out int profileErr);
                if (hProfile == IntPtr.Zero)
                {
                    statusDetail = $"DRS profile error ({profileErr})";
                    return false;
                }

                if (preset == DlssRenderPreset.Default)
                {
                    // Remove overrides so NGX uses driver/title default behavior
                    _drsDeleteSetting(hSession, hProfile, NGX_DLSS_SR_OVERRIDE_RENDER_PRESET_SELECTION_ID);
                    _drsDeleteSetting(hSession, hProfile, NGX_DLSS_SR_OVERRIDE_ID);
                }
                else
                {
                    st = SetDwordSetting(hSession, hProfile, NGX_DLSS_SR_OVERRIDE_ID, NGX_DLSS_SR_OVERRIDE_ON);
                    if (st != NVAPI_OK)
                    {
                        statusDetail = $"DRS override flag error ({st})";
                        return false;
                    }

                    st = SetDwordSetting(hSession, hProfile, NGX_DLSS_SR_OVERRIDE_RENDER_PRESET_SELECTION_ID, (uint)preset);
                    if (st != NVAPI_OK)
                    {
                        statusDetail = $"DRS preset write error ({st})";
                        return false;
                    }
                }

                st = _drsSaveSettings(hSession);
                if (st != NVAPI_OK)
                {
                    statusDetail = $"DRS save error ({st})";
                    return false;
                }

                statusDetail = preset == DlssRenderPreset.Default
                    ? "DRS cleared (Default)"
                    : $"DRS applied ({DlssRenderPresetInfo.GetShortLabel(preset)})";
                return true;
            }
            catch (Exception ex)
            {
                statusDetail = $"DRS exception: {ex.Message}";
                AgaDebugLog.Warn("DLAA", $"NvAPI DRS ApplyPreset({preset}) failed: {ex.Message}");
                return false;
            }
            finally
            {
                if (hSession != IntPtr.Zero)
                {
                    try { _drsDestroySession(hSession); } catch { }
                }
            }
        }

        private static IntPtr FindOrCreateProfile(IntPtr hSession, string exeName, out int lastErr)
        {
            lastErr = NVAPI_OK;
            IntPtr appNameBuf = AllocUnicodeString(exeName);
            IntPtr appStruct = AllocZeroed(SIZE_NVDRS_APPLICATION_V1);
            try
            {
                Marshal.WriteInt32(appStruct, 0, unchecked((int)VER_NVDRS_APPLICATION_V1));
                int st = _drsFindAppByName(hSession, appNameBuf, out IntPtr hProfile, appStruct);
                if (st == NVAPI_OK && hProfile != IntPtr.Zero)
                    return hProfile;

                // Not yet associated with a profile: look up or create our profile, then bind exeName
                IntPtr profNameBuf = AllocUnicodeString(FallbackProfileName);
                try
                {
                    st = _drsFindProfileByName(hSession, profNameBuf, out hProfile);
                    if (st != NVAPI_OK || hProfile == IntPtr.Zero)
                    {
                        IntPtr profStruct = AllocZeroed(SIZE_NVDRS_PROFILE_V1);
                        try
                        {
                            Marshal.WriteInt32(profStruct, 0, unchecked((int)VER_NVDRS_PROFILE_V1));
                            WriteUnicodeString(profStruct, 4, FallbackProfileName);
                            st = _drsCreateProfile(hSession, profStruct, out hProfile);
                            if (st != NVAPI_OK || hProfile == IntPtr.Zero)
                            {
                                lastErr = st;
                                return IntPtr.Zero;
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(profStruct);
                        }
                    }

                    // Bind exeName to the profile
                    ZeroMemory(appStruct, SIZE_NVDRS_APPLICATION_V1);
                    Marshal.WriteInt32(appStruct, 0, unchecked((int)VER_NVDRS_APPLICATION_V1));
                    Marshal.WriteInt32(appStruct, 4, 0); // isPredefined = 0
                    WriteUnicodeString(appStruct, 8, exeName);
                    WriteUnicodeString(appStruct, 8 + UNICODE_STR_BYTES, FallbackProfileName);
                    st = _drsCreateApp(hSession, hProfile, appStruct);
                    // Ignore NVAPI_EXECUTABLE_ALREADY_IN_USE (-164) in case another profile raced
                    if (st != NVAPI_OK && st != -164)
                    {
                        lastErr = st;
                        return IntPtr.Zero;
                    }
                    return hProfile;
                }
                finally
                {
                    Marshal.FreeHGlobal(profNameBuf);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(appStruct);
                Marshal.FreeHGlobal(appNameBuf);
            }
        }

        private static int SetDwordSetting(IntPtr hSession, IntPtr hProfile, uint settingId, uint value)
        {
            IntPtr setting = AllocZeroed(SIZE_NVDRS_SETTING_V1);
            try
            {
                // _NVDRS_SETTING_V1 offsets (#pragma pack(push, 4)):
                //   0:    version (NvU32)
                //   4:    settingName (NvU16[2048] = 4096 bytes)
                //   4100: settingId (NvU32)
                //   4104: settingType (NVDRS_DWORD_TYPE = 0)
                //   4108: settingLocation (0)
                //   4112: isCurrentPredefined (0)
                //   4116: isPredefinedValid (0)
                //   4120: predefined union (4100 bytes)
                //   8220: current union -> u32CurrentValue (NvU32)
                Marshal.WriteInt32(setting, 0, unchecked((int)VER_NVDRS_SETTING_V1));
                Marshal.WriteInt32(setting, 4100, unchecked((int)settingId));
                Marshal.WriteInt32(setting, 4104, 0); // NVDRS_DWORD_TYPE
                Marshal.WriteInt32(setting, 8220, unchecked((int)value));
                return _drsSetSetting(hSession, hProfile, setting);
            }
            finally
            {
                Marshal.FreeHGlobal(setting);
            }
        }

        private static string GetCurrentExecutableName()
        {
            try
            {
                using (var proc = Process.GetCurrentProcess())
                {
                    string path = proc.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path))
                        return Path.GetFileName(path).ToLowerInvariant();
                }
            }
            catch { }
            return null;
        }

        private static IntPtr AllocZeroed(int size)
        {
            IntPtr ptr = Marshal.AllocHGlobal(size);
            ZeroMemory(ptr, size);
            return ptr;
        }

        private static void ZeroMemory(IntPtr ptr, int size)
        {
            byte[] zeros = new byte[Math.Min(size, 4096)];
            int offset = 0;
            while (offset < size)
            {
                int chunk = Math.Min(zeros.Length, size - offset);
                Marshal.Copy(zeros, 0, IntPtr.Add(ptr, offset), chunk);
                offset += chunk;
            }
        }

        private static IntPtr AllocUnicodeString(string value)
        {
            IntPtr ptr = AllocZeroed(UNICODE_STR_BYTES);
            WriteUnicodeString(ptr, 0, value);
            return ptr;
        }

        private static void WriteUnicodeString(IntPtr basePtr, int byteOffset, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            byte[] bytes = Encoding.Unicode.GetBytes(value);
            int maxBytes = UNICODE_STR_BYTES - 2; // leave null terminator
            int len = Math.Min(bytes.Length, maxBytes);
            Marshal.Copy(bytes, 0, IntPtr.Add(basePtr, byteOffset), len);
        }
    }
#endif
}
