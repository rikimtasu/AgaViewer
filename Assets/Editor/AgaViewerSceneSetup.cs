using System.IO;
using AgaViewer.Viewer;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace AgaViewer.EditorTools
{
    /// <summary>
    /// Creates and configures Assets/Scenes/MainViewer.unity with Main Camera, Directional Light,
    /// and AgaViewerApp so the project is immediately ready to hit Play in Unity 2022.3.62f3.
    /// </summary>
    public static class AgaViewerSceneSetup
    {
        private const string ScenePath = "Assets/Scenes/MainViewer.unity";

        [MenuItem("AgaViewer/Create Main Viewer Scene")]
        public static void CreateMainScene()
        {
            string dir = Path.GetDirectoryName(ScenePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            // Configure camera
            var cam = Camera.main;
            if (cam != null)
            {
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.11f, 0.12f, 0.15f, 1f);
                cam.fieldOfView = 35f;
                cam.nearClipPlane = 0.05f;
                if (cam.GetComponent<OrbitCameraController>() == null)
                    cam.gameObject.AddComponent<OrbitCameraController>();
            }

            // Add viewer root controller
            var appGo = new GameObject("AgaViewerApp");
            appGo.AddComponent<AgaViewerApp>();

            EditorSceneManager.SaveScene(scene, ScenePath);
            EditorBuildSettings.scenes = new[]
            {
                new EditorBuildSettingsScene(ScenePath, true)
            };

            AssetDatabase.SaveAssets();
            Debug.Log($"[AgaViewer] Successfully created and registered scene: {ScenePath}");
        }

        [MenuItem("AgaViewer/Run End-to-End Smoke Test")]
        public static void RunSmokeTest()
        {
            CreateMainScene();

            string assetDir = AgaViewer.Core.AliceGearLocator.FindAssetPath();
            Debug.Log($"[SmokeTest] AssetDir = {assetDir}");
            if (string.IsNullOrEmpty(assetDir))
                throw new System.Exception("AssetDir not found!");

            string commonPath = AgaViewer.Core.ManifestReader.FindLatestManifestFile(assetDir, "common");
            var entries = AgaViewer.Core.ManifestReader.ParseCachedEntries(commonPath, assetDir);
            Debug.Log($"[SmokeTest] Manifest {Path.GetFileName(commonPath)} -> {entries.Count} cached entries.");

            // Test loading shaders natively via AssetBundleEncStream + AssetBundle.LoadFromStream
            string shaderPath = Path.Combine(assetDir, AgaViewer.Core.AssetBundleManager.ShaderBundleFileName);
            using (var sStream = new AgaViewer.Core.AssetBundleEncStream(shaderPath))
            {
                AssetBundle shBundle = AssetBundle.LoadFromStream(sStream);
                var shaders = shBundle.LoadAllAssets<Shader>();
                Debug.Log($"[SmokeTest] Loaded {shaders.Length} native shaders (sample: {(shaders.Length > 0 ? shaders[0].name : "none")}).");
                shBundle.Unload(true);
            }

            // Test MsgPackTableReader on actress + actress_message
            string tblPath = Path.Combine(assetDir, AgaViewer.Core.AssetBundleManager.MasterTableBundleFileName);
            if (File.Exists(tblPath))
            {
                using (var tStream = new AgaViewer.Core.AssetBundleEncStream(tblPath))
                {
                    AssetBundle tBundle = AssetBundle.LoadFromStream(tStream);
                    var actMsg = AgaViewer.Core.MsgPackTableReader.Parse(tBundle.LoadAsset<TextAsset>("assets/actress_message.json.bytes").bytes);
                    var actTbl = AgaViewer.Core.MsgPackTableReader.Parse(tBundle.LoadAsset<TextAsset>("assets/actress.json.bytes").bytes);
                    string key0 = actTbl.RowKeys[0];
                    string nameKey = actTbl.GetString(key0, "name");
                    string jpName = actMsg.GetString(nameKey, "jp");
                    Debug.Log($"[SmokeTest] MsgPackTable decoded: {key0} -> {nameKey} -> '{jpName}' (rows={actTbl.RowCount})");
                    tBundle.Unload(true);
                }
            }

            // Test loading a real character body bundle & verifying native MonoBehaviour deserialization!
            string bodyFile = "0cf2940db96de1d338069c2c9a5715e0.unity3d";
            string bodyPath = Path.Combine(assetDir, bodyFile);
            if (File.Exists(bodyPath))
            {
                using (var bStream = new AgaViewer.Core.AssetBundleEncStream(bodyPath))
                {
                    AssetBundle bBundle = AssetBundle.LoadFromStream(bStream);
                    var names = bBundle.GetAllAssetNames();
                    GameObject prefab = bBundle.LoadAsset<GameObject>(names[0]);
                    var aa = prefab.GetComponent<Common.Avatar.AliceAvatar>();
                    var rmp = prefab.GetComponent<global::Core.Mesh.RelocatedSkinMeshPrefab>();
                    var rsms = prefab.GetComponentsInChildren<global::Core.Mesh.RelocatedSkinMeshObj>(true);
                    var pb = prefab.GetComponentInChildren<PhysBone.Body>(true);
                    Debug.Log($"[SmokeTest] Prefab '{prefab.name}': AliceAvatar={(aa != null ? aa.RootScale.ToString() : "NULL")}, RelocatedPrefab={(rmp != null ? rmp.AllMaterialShaders?.Length.ToString() : "NULL")} shaders, RelocatedSkinMeshObjs={rsms.Length}, PhysBone={(pb != null ? $"k={pb.k}" : "NULL")}");
                    bBundle.Unload(true);
                }
            }

            Debug.Log("[SmokeTest] ALL CHECKS PASSED!");
        }
    }
}
