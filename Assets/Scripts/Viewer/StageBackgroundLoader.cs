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
        public Material StageSkyboxMaterial { get; private set; }
        public GameObject StageRoot => _stageRoot;
        public bool HasStage => _stageRoot != null;
        public bool HasSkyBg => _skyBgRoot != null;

        public List<StageSpawnSpot> SpawnSpots { get; } = new List<StageSpawnSpot>();
        private readonly List<GameObject> _stageDesks = new List<GameObject>();
        public bool HasStageDesks => _stageDesks.Count > 0;
        public bool ShowStageDesks { get; private set; } = true;
        public int ActiveSpotIndex { get; private set; } = -1;
        public Transform DefaultStageCamera { get; private set; }
        public Transform DefaultStageLookAt { get; private set; }
        public bool HasInGameCamera
        {
            get
            {
                if (DefaultStageCamera != null) return true;
                for (int i = 0; i < SpawnSpots.Count; i++)
                    if (SpawnSpots[i].CameraNode != null) return true;
                return false;
            }
        }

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
            ActivateStageFxAndAnimations(_stageRoot);
            DiscoverAndApplyStageSkybox(bundle, _stageRoot);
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
            DefaultStageCamera = null;
            DefaultStageLookAt = null;
            if (_stageRoot == null) return;

            var allTransforms = _stageRoot.GetComponentsInChildren<Transform>(true);
            var byName = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);
            foreach (var tr in allTransforms)
            {
                if (!byName.ContainsKey(tr.name))
                    byName[tr.name] = tr;
            }

            // Discover stage-wide fallback embedded Camera & LookAt (handles bg_accessory, cut_gacha_*, Scenario stages, etc.)
            DefaultStageCamera = FindBestCameraInSubtree(_stageRoot.transform);
            if (byName.TryGetValue("lookAt1", out Transform la1)) DefaultStageLookAt = la1;
            else if (byName.TryGetValue("lookAt2", out Transform la2)) DefaultStageLookAt = la2;
            else if (byName.TryGetValue("lookAt3", out Transform la3)) DefaultStageLookAt = la3;
            else if (byName.TryGetValue("camera_LookAt0", out Transform cla0)) DefaultStageLookAt = cla0;
            else if (byName.TryGetValue("camera_LookAt", out Transform cla)) DefaultStageLookAt = cla;

            // Collect standard AGA Home stage character nodes (chara_node0..N, assist_chara_node0)
            // PLUS Dressing Room / Mirror stage nodes (chara_node_dress) and Photo/Gacha/Scenario nodes!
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

            // Extended stage spot discovery (bg_accessory, cut_gacha_*, Scenario/Amusement/Festa/Lab/Intro stages)
            if (candidates.Count == 0)
            {
                if (byName.TryGetValue("AvatarRoot", out Transform avRoot))
                    candidates.Add(avRoot);
                for (int i = 1; i <= 4; i++)
                {
                    if (byName.TryGetValue($"chr_position_0{i}", out Transform gachaPos))
                        candidates.Add(gachaPos);
                }
                if (candidates.Count == 0 && byName.TryGetValue("avatar_model_h_root", out Transform gachaRoot))
                    candidates.Add(gachaRoot);
                if (candidates.Count == 0)
                {
                    for (int i = 0; i <= 4; i++)
                    {
                        if (byName.TryGetValue($"chara{i}", out Transform scChara))
                            candidates.Add(scChara);
                    }
                }
                if (candidates.Count == 0 && byName.TryGetValue("charaAnimNode0", out Transform animChara))
                    candidates.Add(animChara);
            }

            foreach (var node in candidates)
            {
                string n = node.name;
                string suffix = n.StartsWith("chara_node", StringComparison.OrdinalIgnoreCase)
                    ? n.Substring("chara_node".Length)
                    : string.Empty;

                Transform camRoot = null;
                Transform camNode = null;
                Transform lookNode = null;

                if (n.Equals("chara_node_dress", StringComparison.OrdinalIgnoreCase))
                {
                    if (byName.TryGetValue("camera_node_dress", out camRoot))
                    {
                        camNode = FindBestCameraInSubtree(camRoot) ?? camRoot.Find("camera") ?? camRoot;
                        lookNode = FindBestLookAtInSubtree(camRoot);
                    }
                    if (lookNode == null) byName.TryGetValue("camera_LookAt3", out lookNode);
                    if (lookNode == null) byName.TryGetValue("camera_LookAt_dress", out lookNode);
                }
                else if (!string.IsNullOrEmpty(suffix))
                {
                    if (byName.TryGetValue($"camera_node{suffix}", out camRoot))
                    {
                        camNode = FindBestCameraInSubtree(camRoot) ?? camRoot.Find("camera") ?? camRoot;
                        lookNode = FindBestLookAtInSubtree(camRoot);
                    }
                    if (lookNode == null) byName.TryGetValue($"camera_LookAt{suffix}", out lookNode);
                }
                else if (n.Equals("assist_chara_node0", StringComparison.OrdinalIgnoreCase))
                {
                    byName.TryGetValue("assist_camera_LookAt0", out lookNode);
                }
                else if (n.Equals("chara_node", StringComparison.OrdinalIgnoreCase))
                {
                    if (byName.TryGetValue("camera_node", out camRoot))
                    {
                        camNode = FindBestCameraInSubtree(camRoot) ?? camRoot.Find("camera") ?? camRoot;
                        lookNode = FindBestLookAtInSubtree(camRoot);
                    }
                    if (lookNode == null) byName.TryGetValue("camera_LookAt", out lookNode);
                }

                // Fallback to stage-wide camera/lookAt (e.g. bg_accessory StageCamera, cut_gacha cut_camera, ScenarioCamera)
                if (camNode == null)
                    camNode = DefaultStageCamera;
                if (lookNode == null && camNode == DefaultStageCamera)
                    lookNode = DefaultStageLookAt;

                string spotName;
                if (n.Equals("chara_node_dress", StringComparison.OrdinalIgnoreCase))
                    spotName = "Mirror Spot";
                else if (n.Equals("AvatarRoot", StringComparison.OrdinalIgnoreCase) || n.Equals("avatar_model_h_root", StringComparison.OrdinalIgnoreCase))
                    spotName = "Stage Spot";
                else if (n.StartsWith("chr_position_", StringComparison.OrdinalIgnoreCase))
                    spotName = "Gacha Spot " + n.Substring("chr_position_".Length).TrimStart('0');
                else if (n.StartsWith("chara_node", StringComparison.OrdinalIgnoreCase))
                    spotName = n.Replace("chara_node", "Spot ");
                else if (n.StartsWith("assist_chara_node", StringComparison.OrdinalIgnoreCase))
                    spotName = n.Replace("assist_chara_node", "Assist ");
                else if (n.StartsWith("chara", StringComparison.OrdinalIgnoreCase))
                    spotName = "Spot " + n.Substring("chara".Length);
                else
                    spotName = n;

                var ambComp = node.GetComponentInChildren<NodeAmbientColor>(true);
                SpawnSpots.Add(new StageSpawnSpot
                {
                    Name = spotName.Trim(),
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

        private static Transform FindBestCameraInSubtree(Transform root)
        {
            if (root == null) return null;
            Camera bestCam = null;
            int bestScore = int.MinValue;
            foreach (var cam in root.GetComponentsInChildren<Camera>(true))
            {
                if (cam == null) continue;
                string low = cam.gameObject.name.ToLowerInvariant();
                if (low.Contains("mirror") || low.Contains("fx_cam") || low.Contains("fxcam") ||
                    low.Contains("posteffect") || low.Contains("cameraeffect") || low.Contains("bgcamera"))
                    continue;
                // Skip 2D UI/ADV overlay orthographic cameras positioned at pixel coordinates (e.g. 568, 320, -10)
                if (cam.orthographic || cam.transform.localPosition.magnitude > 200f)
                    continue;

                int score = 10;
                if (low == "camera") score = 100;
                else if (low == "stagecamera" || low == "cut_camera") score = 95;
                else if (low.Contains("scenariocamera1") || low.Contains("scenariocamera0") || low.Contains("cameratrans")) score = 80;
                else if (low.Contains("main")) score = 70;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestCam = cam;
                }
            }
            return bestCam != null ? bestCam.transform : null;
        }

        private static Transform FindBestLookAtInSubtree(Transform camRoot)
        {
            if (camRoot == null) return null;
            Transform fallback = null;
            foreach (var tr in camRoot.GetComponentsInChildren<Transform>(true))
            {
                if (tr == null || tr == camRoot) continue;
                string low = tr.name.ToLowerInvariant();
                if (low.Contains("collabo")) continue;
                if (low == "camera_lookat" || low.StartsWith("camera_lookat"))
                    return tr;
                if (fallback == null && low.Contains("lookat"))
                    fallback = tr;
            }
            return fallback;
        }

        public bool TryGetInGameCameraPose(int spotIndex, Vector3 actressFallbackPos, out Vector3 camPos, out Vector3 lookPos)
        {
            camPos = Vector3.zero;
            lookPos = Vector3.zero;
            if (_stageRoot == null) return false;

            Transform camNode = null;
            Transform lookNode = null;
            Transform spotNode = null;

            if (spotIndex >= 0 && spotIndex < SpawnSpots.Count)
            {
                var sp = SpawnSpots[spotIndex];
                camNode = sp.CameraNode;
                lookNode = sp.CameraLookAt;
                spotNode = sp.Node;
            }
            if (camNode == null)
            {
                camNode = DefaultStageCamera;
                if (lookNode == null) lookNode = DefaultStageLookAt;
            }
            if (camNode == null)
                return false;

            camPos = camNode.position;

            // 1. Prefer explicit LookAt node when separated from camera position
            if (lookNode != null && Vector3.Distance(camPos, lookNode.position) >= 0.08f)
            {
                lookPos = lookNode.position;
                return true;
            }

            // 2. Otherwise aim from the in-game camera at the actress spot (chest height ~0.95m)
            Vector3 charFocus = (spotNode != null ? spotNode.position : actressFallbackPos) + Vector3.up * 0.95f;
            if (Vector3.Distance(camPos, charFocus) >= 0.15f)
            {
                lookPos = charFocus;
                return true;
            }

            // 3. Final fallback: use camera's authored forward direction
            lookPos = camPos + camNode.forward * 2.5f;
            return true;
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
            _stageDesks.Clear();
            ActiveSpotIndex = -1;

            if (_stageRoot != null)
            {
                UnityEngine.Object.Destroy(_stageRoot);
                _stageRoot = null;
            }

            if (StageSkyboxMaterial != null)
            {
                if (RenderSettings.skybox == StageSkyboxMaterial)
                    RenderSettings.skybox = null;
                StageSkyboxMaterial = null;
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

            // Collect toggleable desk / dressing-room pedestal / floating collab drone stand objects
            // (homeBg_dresserRoom_desk, desk0_main..deskN_main, drone_scaffold*).
            // Default to hidden in dressing rooms (dstg*) and on stages whose desk stands are floating
            // collab drone scaffolds (e.g. Outdoor Valentine hstg1_3103_03), and visible in normal indoor
            // rooms (e.g. Office hstg1_001_01), while letting the user toggle anytime via Desk: ON/OFF.
            _stageDesks.Clear();
            var deskSet = new HashSet<GameObject>();
            bool hasDroneScaffold = false;
            foreach (var tr in root.GetComponentsInChildren<Transform>(true))
            {
                if (tr == null) continue;
                string nm = tr.name;
                bool isDeskRoot = nm.Equals("homeBg_dresserRoom_desk", StringComparison.OrdinalIgnoreCase) ||
                                  (nm.StartsWith("desk", StringComparison.OrdinalIgnoreCase) &&
                                   nm.EndsWith("_main", StringComparison.OrdinalIgnoreCase));
                bool isDroneScaffold = nm.IndexOf("drone_scaffold", StringComparison.OrdinalIgnoreCase) >= 0;

                if (isDroneScaffold)
                    hasDroneScaffold = true;

                if (isDeskRoot)
                {
                    if (deskSet.Add(tr.gameObject))
                        _stageDesks.Add(tr.gameObject);
                }
            }

            // If any drone_scaffold exists outside a desk*_main parent, include it directly too
            if (hasDroneScaffold)
            {
                foreach (var tr in root.GetComponentsInChildren<Transform>(true))
                {
                    if (tr == null) continue;
                    if (tr.name.IndexOf("drone_scaffold", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    bool coveredByParent = false;
                    for (Transform p = tr.parent; p != null; p = p.parent)
                    {
                        if (deskSet.Contains(p.gameObject))
                        {
                            coveredByParent = true;
                            break;
                        }
                    }

                    if (!coveredByParent && deskSet.Add(tr.gameObject))
                        _stageDesks.Add(tr.gameObject);
                }
            }

            bool isDressingRoom = CurrentStage != null &&
                                  !string.IsNullOrEmpty(CurrentStage.stageId) &&
                                  CurrentStage.stageId.StartsWith("dstg", StringComparison.OrdinalIgnoreCase);
            SetStageDesksVisible(!isDressingRoom && !hasDroneScaffold);
        }

        public void SetStageDesksVisible(bool visible)
        {
            ShowStageDesks = visible;
            for (int i = 0; i < _stageDesks.Count; i++)
            {
                if (_stageDesks[i] != null)
                    _stageDesks[i].SetActive(visible);
            }
        }

        private void DiscoverAndApplyStageSkybox(AssetBundle bundle, GameObject root)
        {
            StageSkyboxMaterial = null;
            Material candidate = null;

            if (root != null)
            {
                foreach (var ms in root.GetComponentsInChildren<MapSetting>(true))
                {
                    if (ms != null && ms.skyboxMaterial != null)
                    {
                        candidate = ms.skyboxMaterial;
                        break;
                    }
                }

                if (candidate == null)
                {
                    foreach (var sb in root.GetComponentsInChildren<Skybox>(true))
                    {
                        if (sb != null && sb.material != null)
                        {
                            candidate = sb.material;
                            break;
                        }
                    }
                }
            }

            if (candidate == null && bundle != null)
            {
                var mats = bundle.LoadAllAssets<Material>();
                if (mats != null)
                {
                    foreach (var m in mats)
                    {
                        if (m == null) continue;
                        string mn = m.name.ToLowerInvariant();
                        string sn = m.shader != null ? m.shader.name.ToLowerInvariant() : string.Empty;
                        if (sn.Contains("skybox") || mn.EndsWith("_sky") || m.HasProperty("_FrontTex"))
                        {
                            candidate = m;
                            break;
                        }
                    }
                }
            }

            if (candidate != null)
            {
                Shader skySh = Resources.Load<Shader>("Shaders/BattleSkybox6Sided")
                            ?? Shader.Find("AgaViewer/BattleSkybox6Sided")
                            ?? Shader.Find("Skybox/6 Sided");
                if (skySh != null)
                    candidate.shader = skySh;

                Texture front = candidate.HasProperty("_FrontTex") ? candidate.GetTexture("_FrontTex") : null;
                Texture back  = candidate.HasProperty("_BackTex")  ? candidate.GetTexture("_BackTex")  : null;
                Texture left  = candidate.HasProperty("_LeftTex")  ? candidate.GetTexture("_LeftTex")  : null;
                Texture right = candidate.HasProperty("_RightTex") ? candidate.GetTexture("_RightTex") : null;
                Texture up    = candidate.HasProperty("_UpTex")    ? candidate.GetTexture("_UpTex")    : null;
                Texture down  = candidate.HasProperty("_DownTex")  ? candidate.GetTexture("_DownTex")  : null;

                StageSkyboxMaterial = candidate;
                RenderSettings.skybox = candidate;
                Debug.Log($"[AgaViewer][Skybox] Applied '{candidate.name}' shader='{candidate.shader?.name}' F={front != null} B={back != null} L={left != null} R={right != null} U={up != null} D={down != null}");
            }
        }

        /// <summary>
        /// Ensures embedded stage VFX (ParticleSystems, TrailRenderers) and animated stage props
        /// (Animators like floating chocolates, monitors, banners, treadmills, and legacy Animations)
        /// actually play in the viewer without relying on stripped game-only controller scripts.
        /// </summary>
        private static void ActivateStageFxAndAnimations(GameObject root)
        {
            if (root == null) return;

            foreach (var ps in root.GetComponentsInChildren<ParticleSystem>(true))
            {
                if (ps == null) continue;
                if (ps.gameObject.activeInHierarchy)
                {
                    if (!ps.isPlaying)
                        ps.Play(true);
                }
            }

            foreach (var anim in root.GetComponentsInChildren<Animator>(true))
            {
                if (anim == null || !anim.gameObject.activeInHierarchy) continue;
                if (anim.runtimeAnimatorController != null)
                {
                    anim.enabled = true;
                    anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                }
            }

            foreach (var legacyAnim in root.GetComponentsInChildren<Animation>(true))
            {
                if (legacyAnim == null || !legacyAnim.gameObject.activeInHierarchy) continue;
                legacyAnim.enabled = true;
                legacyAnim.cullingType = AnimationCullingType.AlwaysAnimate;
                if (!legacyAnim.isPlaying && legacyAnim.clip != null)
                    legacyAnim.Play();
            }
        }

        private void ApplyStageShaders(GameObject root)
        {
            bool isOpenGLCore = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore;

            foreach (var rend in root.GetComponentsInChildren<Renderer>(true))
            {
                if (rend == null) continue;
                // Stage interiors already have baked lighting; disable shadow casting so ceilings/walls
                // never block the directional light on actresses, while keeping shadow receiving ON!
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                bool isFxRenderer = rend is ParticleSystemRenderer || rend is TrailRenderer || rend is LineRenderer;
                rend.receiveShadows = !isFxRenderer;
                var mats = rend.sharedMaterials;
                bool anyFxMat = isFxRenderer;
                for (int i = 0; i < mats.Length; i++)
                {
                    Material mat = mats[i];
                    if (mat == null) continue;

                    string currName = mat.shader != null ? mat.shader.name : string.Empty;
                    string currLower = currName.ToLowerInvariant();
                    string matLower = mat.name.ToLowerInvariant();

                    // Full-screen post/blit shaders on a stage mesh would draw as a solid quad: hide the renderer.
                    if (AssetBundleManager.IsScreenSpaceFxShader(currName))
                    {
                        rend.enabled = false;
                        break;
                    }

                    // bg1_* backdrop stages are flat textured planes drawn with Alice/UniversalFade (unsupported here).
                    // Draw them with the unlit map ports instead of the outlined character toon fallback. Their _Color is
                    // (0,0,0,0), which would make the transparent port discard every pixel, so reset it to white.
                    // No HasProperty("_MainTex") test: it returns false while the unsupported native shader is assigned,
                    // even though the texture is present.
                    if (currName == "Alice/UniversalFade" && mat.mainTexture != null)
                    {
                        int rq = mat.renderQueue;
                        bool overlay = rq >= 2500;
                        Shader bgSh = Shader.Find(overlay ? "AgaViewer/Alice_Map_Transparent" : "AgaViewer/Alice_Map_01");
                        if (bgSh != null)
                        {
                            mat.shader = bgSh;
                            mat.renderQueue = rq;
                            if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
                        }
                        continue;
                    }

                    // Properly preserve & repair native AGA VFX / Particles / Additive Planes / Holograms / Distortion on 3D stages!
                    bool isStageFxShader = isFxRenderer ||
                        currLower.Contains("fx_standard") ||
                        currLower.Contains("eff_") ||
                        currLower.Contains("distortionplane") ||
                        currLower.Contains("particles/") ||
                        currLower.Contains("plane_add") ||
                        currLower.Contains("alpha_holo") ||
                        currLower.Contains("sfholo") ||
                        currLower.Contains("gpup/dance_gradation") ||
                        currLower.Contains("gpup/debris") ||
                        currLower.Contains("scenario/emotion") ||
                        ((string.IsNullOrEmpty(currName) || currName == "Hidden/InternalErrorShader") &&
                         (matLower.Contains("_fxs") || matLower.Contains("eff_") || matLower.Contains("_add") ||
                          matLower.Contains("holo") || matLower.Contains("beam") || matLower.Contains("flare") ||
                          matLower.Contains("glow")));

                    if (isStageFxShader)
                    {
                        anyFxMat = true;
                        AnimationEffectPlayer.FixFxMaterial(mat, _bundles, rend);
                        if (rend is ParticleSystemRenderer psr && psr.trailMaterial != null)
                        {
                            Material trailMat = new Material(psr.trailMaterial);
                            AnimationEffectPlayer.FixFxMaterial(trailMat, _bundles, null);
                            psr.trailMaterial = trailMat;
                        }
                        continue;
                    }

                    bool isSkyboxMat = currLower.Contains("skybox") || mat.HasProperty("_FrontTex") || mat.HasProperty("_BackTex");
                    if (isSkyboxMat)
                    {
                        if (mat.shader == null || currName == "Hidden/InternalErrorShader" || !mat.shader.isSupported)
                        {
                            Shader skySh = Shader.Find("AgaViewer/BattleSkybox6Sided") ?? Shader.Find("Skybox/6 Sided");
                            if (skySh != null)
                                mat.shader = skySh;
                        }
                        continue;
                    }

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
                if (anyFxMat)
                    rend.receiveShadows = false;
            }
        }
    }
}
