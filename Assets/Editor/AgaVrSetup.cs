using System;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace AgaViewer.Editor
{
    /// <summary>
    /// Automatically configures Unity XR Plug-in Management + OpenXR for Standalone Windows x64:
    /// - InitManagerOnStart = false (desktop launches cleanly; VR starts on demand via Enter VR / F9 / -vr)
    /// - OpenXRLoader enabled on BuildTargetGroup.Standalone
    /// - Multi-Pass stereo rendering (ensures full compatibility with native AGA AssetBundle shaders)
    /// - Common PCVR controller interaction profiles enabled (Quest/Oculus, Index, Vive, WMR, Simple)
    /// </summary>
    [InitializeOnLoad]
    public static class AgaVrSetup
    {
        private const string XrSettingsDir = "Assets/XR";
        private const string XrPerTargetAssetPath = "Assets/XR/XRGeneralSettingsPerBuildTarget.asset";
        private const string XrSettingsKey = "com.unity.xr.management.loader_settings";
        private const string SessionKeyConfigured = "AgaViewer_OpenXrAutoConfigured_v1";

        private static readonly string[] DefaultInteractionProfileTypes =
        {
            "UnityEngine.XR.OpenXR.Features.Interactions.OculusTouchControllerProfile",
            "UnityEngine.XR.OpenXR.Features.Interactions.ValveIndexControllerProfile",
            "UnityEngine.XR.OpenXR.Features.Interactions.HTCViveControllerProfile",
            "UnityEngine.XR.OpenXR.Features.Interactions.MicrosoftMotionControllerProfile",
            "UnityEngine.XR.OpenXR.Features.Interactions.KHRSimpleControllerProfile"
        };

        static AgaVrSetup()
        {
            EditorApplication.delayCall += () =>
            {
                if (SessionState.GetBool(SessionKeyConfigured, false))
                    return;
                if (EnsureOpenXrConfigured(silent: true))
                    SessionState.SetBool(SessionKeyConfigured, true);
            };
        }

        [MenuItem("AgaViewer/Setup Native VR (OpenXR)")]
        public static void SetupNativeVrMenu()
        {
            if (EnsureOpenXrConfigured(silent: false))
                Debug.Log("[AgaViewer VR] Native OpenXR setup completed for Standalone Windows (Multi-Pass, on-demand init).");
        }

        public static bool EnsureOpenXrConfigured(bool silent)
        {
            Type perTargetType = Type.GetType("UnityEditor.XR.Management.XRGeneralSettingsPerBuildTarget, Unity.XR.Management.Editor");
            Type generalType = Type.GetType("UnityEngine.XR.Management.XRGeneralSettings, Unity.XR.Management");
            Type managerType = Type.GetType("UnityEngine.XR.Management.XRManagerSettings, Unity.XR.Management");
            Type metadataStoreType = Type.GetType("UnityEditor.XR.Management.Metadata.XRPackageMetadataStore, Unity.XR.Management.Editor");
            Type openXrLoaderType = Type.GetType("UnityEngine.XR.OpenXR.OpenXRLoader, Unity.XR.OpenXR");
            Type openXrSettingsType = Type.GetType("UnityEngine.XR.OpenXR.OpenXRSettings, Unity.XR.OpenXR");
            Type openXrEditorSettingsType = Type.GetType("UnityEditor.XR.OpenXR.OpenXRSettingsEditor, Unity.XR.OpenXR.Editor")
                                         ?? Type.GetType("UnityEngine.XR.OpenXR.OpenXRSettings, Unity.XR.OpenXR");

            if (perTargetType == null || generalType == null || managerType == null || openXrLoaderType == null)
            {
                if (!silent)
                    Debug.LogWarning("[AgaViewer VR] XR Plug-in Management / OpenXR packages are not yet resolved. Wait for Package Manager to finish importing com.unity.xr.management & com.unity.xr.openxr, then run AgaViewer -> Setup Native VR (OpenXR).");
                return false;
            }

            try
            {
                // 1. Ensure XRGeneralSettingsPerBuildTarget asset exists & is registered in EditorBuildSettings
                UnityEngine.Object perTargetObj = null;
                if (EditorBuildSettings.TryGetConfigObject(XrSettingsKey, out UnityEngine.Object existing) && existing != null)
                {
                    perTargetObj = existing;
                }
                else
                {
                    if (!Directory.Exists(XrSettingsDir))
                        Directory.CreateDirectory(XrSettingsDir);

                    perTargetObj = AssetDatabase.LoadAssetAtPath(XrPerTargetAssetPath, perTargetType);
                    if (perTargetObj == null)
                    {
                        perTargetObj = ScriptableObject.CreateInstance(perTargetType);
                        AssetDatabase.CreateAsset(perTargetObj, XrPerTargetAssetPath);
                    }
                    EditorBuildSettings.AddConfigObject(XrSettingsKey, perTargetObj, true);
                }

                // 2. Ensure XRGeneralSettings + XRManagerSettings exist for Standalone
                MethodInfo settingsForTargetMethod = perTargetType.GetMethod("SettingsForBuildTarget", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo setSettingsForTargetMethod = perTargetType.GetMethod("SetSettingsForBuildTarget", BindingFlags.Public | BindingFlags.Instance);
                object standaloneGeneral = settingsForTargetMethod?.Invoke(perTargetObj, new object[] { BuildTargetGroup.Standalone });

                if (standaloneGeneral == null)
                {
                    ScriptableObject genSo = ScriptableObject.CreateInstance(generalType);
                    genSo.name = "Standalone Settings";
                    AssetDatabase.AddObjectToAsset(genSo, perTargetObj);

                    ScriptableObject mgrSo = ScriptableObject.CreateInstance(managerType);
                    mgrSo.name = "Standalone Providers";
                    AssetDatabase.AddObjectToAsset(mgrSo, genSo);

                    generalType.GetProperty("Manager", BindingFlags.Public | BindingFlags.Instance)?.SetValue(genSo, mgrSo);
                    setSettingsForTargetMethod?.Invoke(perTargetObj, new object[] { BuildTargetGroup.Standalone, genSo });
                    standaloneGeneral = genSo;
                }

                // Desktop-first: do NOT auto-start SteamVR/OpenXR at launch; user enters VR via UI / F9 / -vr
                PropertyInfo initOnStartProp = generalType.GetProperty("InitManagerOnStart", BindingFlags.Public | BindingFlags.Instance);
                if (initOnStartProp != null && (bool)initOnStartProp.GetValue(standaloneGeneral))
                    initOnStartProp.SetValue(standaloneGeneral, false);

                object standaloneManager = generalType.GetProperty("Manager", BindingFlags.Public | BindingFlags.Instance)?.GetValue(standaloneGeneral);
                if (standaloneManager == null)
                {
                    ScriptableObject mgrSo = ScriptableObject.CreateInstance(managerType);
                    mgrSo.name = "Standalone Providers";
                    AssetDatabase.AddObjectToAsset(mgrSo, (UnityEngine.Object)standaloneGeneral);
                    generalType.GetProperty("Manager", BindingFlags.Public | BindingFlags.Instance)?.SetValue(standaloneGeneral, mgrSo);
                    standaloneManager = mgrSo;
                }

                // 3. Assign OpenXRLoader if not already assigned
                bool hasOpenXrLoader = false;
                PropertyInfo loadersProp = managerType.GetProperty("activeLoaders", BindingFlags.Public | BindingFlags.Instance);
                if (loadersProp?.GetValue(standaloneManager) is System.Collections.IEnumerable loaders)
                {
                    foreach (object l in loaders)
                    {
                        if (l != null && openXrLoaderType.IsInstanceOfType(l))
                        {
                            hasOpenXrLoader = true;
                            break;
                        }
                    }
                }

                if (!hasOpenXrLoader && metadataStoreType != null)
                {
                    MethodInfo assignMethod = metadataStoreType.GetMethod(
                        "AssignLoader",
                        BindingFlags.Public | BindingFlags.Static,
                        null,
                        new[] { managerType, typeof(string), typeof(BuildTargetGroup) },
                        null);
                    assignMethod?.Invoke(null, new object[] { standaloneManager, openXrLoaderType.FullName, BuildTargetGroup.Standalone });
                }

                // 4. Configure OpenXRSettings (Multi-Pass stereo + common PCVR controller profiles)
                if (openXrSettingsType != null)
                {
                    MethodInfo getSettingsMethod = openXrSettingsType.GetMethod("GetSettingsForBuildTargetGroup", BindingFlags.Public | BindingFlags.Static);
                    object openXrSettings = getSettingsMethod?.Invoke(null, new object[] { BuildTargetGroup.Standalone });
                    if (openXrSettings != null)
                    {
                        // RenderMode.MultiPass (value 0) for full compatibility with native AGA shaders
                        PropertyInfo renderModeProp = openXrSettingsType.GetProperty("renderMode", BindingFlags.Public | BindingFlags.Instance);
                        if (renderModeProp != null && renderModeProp.PropertyType.IsEnum)
                        {
                            object multiPassVal = Enum.Parse(renderModeProp.PropertyType, "MultiPass");
                            renderModeProp.SetValue(openXrSettings, multiPassVal);
                        }

                        // Enable standard PCVR controller profiles
                        MethodInfo getFeatureMethod = openXrSettingsType.GetMethod("GetFeature", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Type) }, null);
                        if (getFeatureMethod != null)
                        {
                            foreach (string profileName in DefaultInteractionProfileTypes)
                            {
                                Type profileType = Type.GetType(profileName + ", Unity.XR.OpenXR");
                                if (profileType == null) continue;
                                object feature = getFeatureMethod.Invoke(openXrSettings, new object[] { profileType });
                                if (feature != null)
                                {
                                    PropertyInfo enabledProp = feature.GetType().GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);
                                    if (enabledProp != null && !(bool)enabledProp.GetValue(feature))
                                        enabledProp.SetValue(feature, true);
                                }
                            }
                        }

                        EditorUtility.SetDirty((UnityEngine.Object)openXrSettings);
                    }
                }

                EditorUtility.SetDirty(perTargetObj);
                AssetDatabase.SaveAssets();
                return true;
            }
            catch (Exception ex)
            {
                if (!silent)
                    Debug.LogError($"[AgaViewer VR] Failed to configure OpenXR: {ex}");
                return false;
            }
        }
    }
}
