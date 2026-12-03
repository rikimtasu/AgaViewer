using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AgaViewer.Core;
using Scenario.Home;
using UnityEngine;

namespace AgaViewer.Viewer
{
    public sealed class StageSpawnSpot
    {
        public string Name;
        public Transform Node;
        public Transform CameraNode;
        public Transform CameraLookAt;
        public bool HasNodeAmbient;
        public Color NodeAmbientColor = Color.white;
    }

    /// <summary>
    /// Loads and manages an in-game 3D stage or home background prefab (hstg1_*, bg1_*, stg1_*)
    /// read-only from the DMM cache, discovers official in-game actress spawn locators (chara_node0..4)
    /// and camera points (camera_node0..3 / camera_LookAt0..3), and applies DX11/GLCore stage shaders.
    /// </summary>
    public sealed class StageBackgroundLoader
    {
        private readonly AssetBundleManager _bundles;
        private GameObject _stageRoot;
        private string _loadedBundleFile;

        private GameObject _skyBgRoot;
        private string _loadedSkyBundleFile;

        public IndexedStage CurrentStage { get; private set; }
        public IndexedStage CurrentSkyBg { get; private set; }
        public GameObject StageRoot => _stageRoot;
        public bool HasStage => _stageRoot != null;
        public bool HasSkyBg => _skyBgRoot != null;

        public List<StageSpawnSpot> SpawnSpots { get; } = new List<StageSpawnSpot>();
        public int ActiveSpotIndex { get; private set; } = -1;

        public Vector3 StageOffset { get; set; } = Vector3.zero;
        public float Yaw { get; set; } = 0f;
        public float Scale { get; set; } = 1f;

        public StageBackgroundLoader(AssetBundleManager bundles)
        {
            _bundles = bundles;
        }

        public IEnumerator LoadStageAsync(IndexedStage stage, Action<string> onStatus = null)
        {
            UnloadStage();
            if (stage == null)
                yield break;

            CurrentStage = stage;
            onStatus?.Invoke($"Loading 3D stage: {stage.displayName}...");

            AssetBundle bundle = null;
            yield return _bundles.LoadBundleAsync(stage.bundleFile, persistent: false, b => bundle = b);
            if (bundle == null)
            {
                onStatus?.Invoke($"Failed to load stage bundle: {stage.bundleFile}");
                CurrentStage = null;
                yield break;
            }

            _loadedBundleFile = stage.bundleFile;

            var req = bundle.LoadAssetAsync<GameObject>(stage.assetPath);
            yield return req;

            var prefab = req.asset as GameObject;
            if (prefab == null)
            {
                onStatus?.Invoke($"No prefab found at {stage.assetPath}");
                UnloadStage();
                yield break;
            }

            // Wrap prefab inside a clean container so we NEVER overwrite the prefab's own root rotation/position
            // (e.g. hstg1_80009_01 has an essential root rotation of (0, 0.71, -0.71, 0) for Maya/Max Z-up conversion!)
            _stageRoot = new GameObject($"Stage_{stage.stageId}");
            GameObject instance = UnityEngine.Object.Instantiate(prefab, _stageRoot.transform, false);
            instance.name = prefab.name;

            // Disable embedded Cameras / AudioListeners so the stage never hijacks our viewer camera
            foreach (var cam in _stageRoot.GetComponentsInChildren<Camera>(true))
                cam.enabled = false;
            foreach (var al in _stageRoot.GetComponentsInChildren<AudioListener>(true))
                al.enabled = false;

            ResetStageTransform();
            ApplyStageShaders(_stageRoot);
            SetupPlanarMirrors(_stageRoot);
            DiscoverSpawnSpots();

            onStatus?.Invoke(SpawnSpots.Count > 0
                ? $"Loaded 3D stage: {stage.displayName} ({SpawnSpots.Count} in-game actress spots)"
                : $"Loaded 3D stage: {stage.displayName}");
        }

        private void DiscoverSpawnSpots()
        {
            SpawnSpots.Clear();
            ActiveSpotIndex = -1;
            if (_stageRoot == null) return;

            var allTransforms = _stageRoot.GetComponentsInChildren<Transform>(true);
            var byName = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);
            foreach (var tr in allTransforms)
            {
                if (!byName.ContainsKey(tr.name))
                    byName[tr.name] = tr;
            }

            // Collect standard AGA Home stage character nodes (chara_node0..N, assist_chara_node0)
            // PLUS Dressing Room / Mirror stage nodes (chara_node_dress) and Photo/Generic chara nodes!
            var candidates = new List<Transform>();
            for (int i = 0; i < 8; i++)
            {
                if (byName.TryGetValue($"chara_node{i}", out Transform cn))
                    candidates.Add(cn);
            }
            if (byName.TryGetValue("chara_node_dress", out Transform dressCn))
                candidates.Add(dressCn);
            if (byName.TryGetValue("assist_chara_node0", out Transform acn))
                candidates.Add(acn);
            if (candidates.Count == 0 && byName.TryGetValue("chara_node", out Transform genericCn))
                candidates.Add(genericCn);

            foreach (var node in candidates)
            {
                string n = node.name;
                string suffix = n.StartsWith("chara_node", StringComparison.OrdinalIgnoreCase)
                    ? n.Substring("chara_node".Length)
                    : string.Empty;

                Transform camNode = null;
                Transform lookNode = null;
                if (n.Equals("chara_node_dress", StringComparison.OrdinalIgnoreCase))
                {
                    if (byName.TryGetValue("camera_node_dress", out Transform dressCamRoot))
                    {
                        // In dstg1_*, camera_node_dress/camera sits ~1.26m back looking at camera_LookAt3 & the mirror!
                        Transform nestedCam = dressCamRoot.Find("camera");
                        camNode = nestedCam != null ? nestedCam : dressCamRoot;
                    }
                    byName.TryGetValue("camera_LookAt3", out lookNode);
                    if (lookNode == null) byName.TryGetValue("camera_LookAt_dress", out lookNode);
                }
                else if (!string.IsNullOrEmpty(suffix))
                {
                    byName.TryGetValue($"camera_node{suffix}", out camNode);
                    byName.TryGetValue($"camera_LookAt{suffix}", out lookNode);
                }
                else if (n.Equals("assist_chara_node0", StringComparison.OrdinalIgnoreCase))
                {
                    byName.TryGetValue("assist_camera_LookAt0", out lookNode);
                }
                else if (n.Equals("chara_node", StringComparison.OrdinalIgnoreCase))
                {
                    byName.TryGetValue("camera_node", out camNode);
                    byName.TryGetValue("camera_LookAt", out lookNode);
                }

                string spotName = n.Equals("chara_node_dress", StringComparison.OrdinalIgnoreCase)
                    ? "Mirror Spot"
                    : n.Replace("chara_node", "Spot ").Replace("assist_Spot ", "Assist ");

                var ambComp = node.GetComponentInChildren<NodeAmbientColor>(true);
                SpawnSpots.Add(new StageSpawnSpot
                {
                    Name = spotName,
                    Node = node,
                    CameraNode = camNode,
                    CameraLookAt = lookNode,
                    HasNodeAmbient = ambComp != null,
                    NodeAmbientColor = ambComp != null ? ambComp.AmbientColor : Color.white
                });
            }

            if (SpawnSpots.Count > 0)
                ActiveSpotIndex = 0;
        }

        public bool TryGetSpotPose(int spotIndex, out Vector3 worldPos, out Quaternion worldRot, out StageSpawnSpot spot)
        {
            worldPos = Vector3.zero;
            worldRot = Quaternion.identity;
            spot = null;

            if (spotIndex < 0 || spotIndex >= SpawnSpots.Count)
                return false;

            spot = SpawnSpots[spotIndex];
            if (spot.Node == null)
                return false;

            ActiveSpotIndex = spotIndex;

            // Prefer nested "posture" child under chara_node/shake/posture if present (exact in-game character root)
            Transform targetNode = spot.Node;
            foreach (var tr in spot.Node.GetComponentsInChildren<Transform>(true))
            {
                if (tr.name.Equals("posture", StringComparison.OrdinalIgnoreCase))
                {
                    targetNode = tr;
                    break;
                }
            }

            worldPos = targetNode.position;

            // Determine upright yaw: prefer facing toward the paired in-game camera if available,
            // otherwise use the node's upright world forward vector.
            Vector3 fwd = Vector3.zero;
            if (spot.CameraNode != null)
            {
                fwd = spot.CameraNode.position - worldPos;
                fwd.y = 0f;
            }
            if (fwd.sqrMagnitude < 0.001f)
            {
                fwd = targetNode.forward;
                fwd.y = 0f;
            }
            worldRot = fwd.sqrMagnitude > 0.001f
                ? Quaternion.LookRotation(fwd.normalized, Vector3.up)
                : Quaternion.identity;
            return true;
        }

        public void ResetStageTransform()
        {
            StageOffset = Vector3.zero;
            Yaw = 0f;
            Scale = 1f;
            ApplyTransform();
        }

        public void ApplyTransform()
        {
            if (_stageRoot == null) return;
            _stageRoot.transform.position = StageOffset;
            _stageRoot.transform.rotation = Quaternion.Euler(0f, Yaw, 0f);
            _stageRoot.transform.localScale = Vector3.one * Scale;
        }

        public IEnumerator LoadSkyBgAsync(IndexedStage skyStage, Action<string> onStatus = null)
        {
            UnloadSkyBg();
            if (skyStage == null)
                yield break;

            CurrentSkyBg = skyStage;
            onStatus?.Invoke($"Loading Sky/BG dome: {skyStage.displayName}...");

            AssetBundle bundle = null;
            yield return _bundles.LoadBundleAsync(skyStage.bundleFile, persistent: false, b => bundle = b);
            if (bundle == null)
            {
                CurrentSkyBg = null;
                yield break;
            }

            _loadedSkyBundleFile = skyStage.bundleFile;
            var req = bundle.LoadAssetAsync<GameObject>(skyStage.assetPath);
            yield return req;

            var prefab = req.asset as GameObject;
            if (prefab == null)
            {
                UnloadSkyBg();
                yield break;
            }

            _skyBgRoot = UnityEngine.Object.Instantiate(prefab);
            _skyBgRoot.name = $"SkyBG_{skyStage.stageId}";
            foreach (var cam in _skyBgRoot.GetComponentsInChildren<Camera>(true)) cam.enabled = false;
            foreach (var al in _skyBgRoot.GetComponentsInChildren<AudioListener>(true)) al.enabled = false;
            ApplyStageShaders(_skyBgRoot);

            onStatus?.Invoke($"Layered Sky/BG: {skyStage.stageId}");
        }

        public void UnloadSkyBg()
        {
            if (_skyBgRoot != null)
            {
                UnityEngine.Object.Destroy(_skyBgRoot);
                _skyBgRoot = null;
            }
            if (!string.IsNullOrEmpty(_loadedSkyBundleFile))
            {
                if (_loadedSkyBundleFile != _loadedBundleFile)
                    _bundles.UnloadBundle(_loadedSkyBundleFile, true);
                _loadedSkyBundleFile = null;
            }
            CurrentSkyBg = null;
        }

        public void UnloadStage()
        {
            SpawnSpots.Clear();
            ActiveSpotIndex = -1;

            if (_stageRoot != null)
            {
                UnityEngine.Object.Destroy(_stageRoot);
                _stageRoot = null;
            }

            if (!string.IsNullOrEmpty(_loadedBundleFile))
            {
                if (_loadedBundleFile != _loadedSkyBundleFile)
                    _bundles.UnloadBundle(_loadedBundleFile, true);
                _loadedBundleFile = null;
            }

            CurrentStage = null;
        }

        public void UnloadAll()
        {
            UnloadStage();
            UnloadSkyBg();
        }

        private void SetupPlanarMirrors(GameObject root)
        {
            if (root == null) return;

            var meshRenderers = root.GetComponentsInChildren<MeshRenderer>(true);
            Renderer mirrorOverlay = null;
            var mirrorSurfaces = new List<MeshRenderer>();

            foreach (var mr in meshRenderers)
            {
                if (mr == null || !mr.gameObject.activeInHierarchy) continue;
                string objName = mr.gameObject.name.ToLowerInvariant();
                string parentName = mr.transform.parent != null ? mr.transform.parent.name.ToLowerInvariant() : string.Empty;

                if (objName.Contains("mirrorover") || parentName.Contains("mirrorover"))
                {
                    mirrorOverlay = mr;
                    // Force transparent shader with _Clip_Mask support so mirror glass sheen never obscures the reflection
                    Shader transSh = Shader.Find("AgaViewer/Alice_Map_Transparent");
                    if (transSh != null)
                    {
                        var mats = mr.sharedMaterials;
                        for (int i = 0; i < mats.Length; i++)
                        {
                            if (mats[i] != null)
                            {
                                mats[i].shader = transSh;
                                mats[i].renderQueue = 3001;
                                // Keep mirror glass sheen subtle so it doesn't haze the crisp reflection
                                if (mats[i].HasProperty("_Color"))
                                    mats[i].SetColor("_Color", new Color(1f, 1f, 1f, 0.35f));
                            }
                        }
                    }
                    continue;
                }

                if (objName == "mirror" || objName.EndsWith("_mirror") || objName.Contains("mirror_surface"))
                {
                    var mf = mr.GetComponent<MeshFilter>();
                    if (mf != null && mf.sharedMesh != null && mf.sharedMesh.vertexCount <= 64)
                    {
                        mirrorSurfaces.Add(mr);
                    }
                }
            }

            foreach (var surf in mirrorSurfaces)
            {
                surf.gameObject.layer = PlanarMirrorRenderer.MirrorLayer;
                var planar = surf.gameObject.GetComponent<PlanarMirrorRenderer>();
                if (planar == null)
                    planar = surf.gameObject.AddComponent<PlanarMirrorRenderer>();
                planar.PairedOverlayRenderer = mirrorOverlay;
            }
            if (mirrorOverlay != null)
                mirrorOverlay.gameObject.layer = PlanarMirrorRenderer.MirrorLayer;

            // Hide the accessory display pedestal (homeBg_dresserRoom_desk / desk0_main) in dressing rooms
            // so the full actress stands cleanly on the floor in front of the mirror instead of clipping into the box.
            foreach (var tr in root.GetComponentsInChildren<Transform>(true))
            {
                if (tr == null) continue;
                string nm = tr.name;
                if (nm.Equals("homeBg_dresserRoom_desk", StringComparison.OrdinalIgnoreCase) ||
                    nm.Equals("desk0_main", StringComparison.OrdinalIgnoreCase))
                {
                    tr.gameObject.SetActive(false);
                }
            }
        }

        private void ApplyStageShaders(GameObject root)
        {
            bool isOpenGLCore = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore;

            foreach (var rend in root.GetComponentsInChildren<Renderer>(true))
            {
                if (rend == null) continue;
                var mats = rend.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                {
                    Material mat = mats[i];
                    if (mat == null) continue;

                    string currName = mat.shader != null ? mat.shader.name : string.Empty;
                    string matLower = mat.name.ToLowerInvariant();
                    bool isMirrorOverMat = matLower.Contains("mirrorover") || mat.HasProperty("_Clip_Mask");
                    bool needsReplace = isMirrorOverMat
                                     || mat.shader == null
                                     || currName == "Hidden/InternalErrorShader"
                                     || !mat.shader.isSupported
                                     || (!isOpenGLCore && !currName.StartsWith("AgaViewer/", StringComparison.Ordinal) && !currName.StartsWith("Unlit/", StringComparison.Ordinal));

                    if (needsReplace)
                    {
                        string hint = currName;
                        if (isMirrorOverMat)
                        {
                            hint = "Alice/Alice_Map_Transparent";
                        }
                        else if (string.IsNullOrEmpty(hint) || hint == "Hidden/InternalErrorShader")
                        {
                            if (matLower.Contains("alpha") || matLower.Contains("trans") || matLower.Contains("glass") || matLower.Contains("window") || matLower.Contains("star") || matLower.Contains("fx") || matLower.Contains("eff"))
                                hint = "Alice/Alice_Map_Transparent";
                            else
                                hint = "Alice/Alice_Map_01";
                        }

                        Shader sh = _bundles.FindShader(hint);
                        if (sh != null)
                            mat.shader = sh;
                    }
                }
            }
        }
    }
}
