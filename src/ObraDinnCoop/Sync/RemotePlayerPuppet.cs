using System;
using ObraDinnCoop.Net;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace ObraDinnCoop.Sync
{
    /// <summary>
    /// Renders a native 1-bit investigator silhouette for the remote co-op partner.
    /// Placed strictly on the "Crew" layer at scene root (DontDestroyOnLoad) with
    /// zero colliders and ShadowCastingMode.Off.
    /// </summary>
    public static class RemotePlayerPuppet
    {
        private const string PuppetRootName = "ObraDinnCoop_RemotePlayerPuppet";
        private const float SmoothSpeed = 14f;
        private const float SnapDistanceSq = 36f; // 6 m

        private static GameObject _root;
        private static Transform _bodyPivot;
        private static Transform _headPivot;
        private static Transform _heldRoot;
        private static GameObject _heldBook;
        private static GameObject _heldWatch;
        private static GameObject _heldFree;

        private static Material _bodyMaterial;
        private static Material _accentMaterial;
        private static string _materialScene = string.Empty;
        private static bool _usingFallbackMaterial;

        private static bool _hasPose;
        private static string _targetScene = string.Empty;
        private static Vector3 _targetPos;
        private static float _targetYaw;
        private static float _targetPitch;
        private static float _targetCrouchT;
        private static byte _targetHeldState;
        private static float _lastPoseRealTime;

        private static Vector3 _currentPos;
        private static float _currentYaw;
        private static float _currentPitch;
        private static float _currentCrouchT;
        private static bool _isVisible;
        private static string _lastActiveScene = string.Empty;
        private static int _crewLayer = -1;

        public static bool IsVisible { get { return _isVisible; } }
        public static string CurrentScene { get { return _targetScene; } }
        public static Vector3 CurrentPosition { get { return _currentPos; } }
        public static float CurrentYaw { get { return _currentYaw; } }
        public static float CurrentPitch { get { return _currentPitch; } }
        public static byte CurrentHeldState { get { return _targetHeldState; } }
        public static bool HasPose { get { return _hasPose; } }
        public static float LastPoseRealTime { get { return _lastPoseRealTime; } }

        public static Vector3 HeadWorldPosition
        {
            get
            {
                if (_headPivot != null)
                {
                    return _headPivot.position + new Vector3(0f, 0.35f, 0f);
                }
                return _currentPos + new Vector3(0f, 1.95f - (_currentCrouchT * 0.35f), 0f);
            }
        }

        public static void Initialize()
        {
            EnsureCreated();
            Hide();
        }

        public static void Shutdown()
        {
            ResetState();
            if (_root != null)
            {
                UnityEngine.Object.Destroy(_root);
                _root = null;
            }
            _bodyPivot = null;
            _headPivot = null;
            _heldRoot = null;
            _heldBook = null;
            _heldWatch = null;
            _heldFree = null;
            DestroyMaterials();
        }

        public static void ResetState()
        {
            _hasPose = false;
            _targetScene = string.Empty;
            _targetHeldState = 0;
            _targetCrouchT = 0f;
            _currentCrouchT = 0f;
            _lastPoseRealTime = 0f;
            Hide();
        }

        public static void Hide()
        {
            _isVisible = false;
            if (_root != null && _root.activeSelf)
            {
                _root.SetActive(false);
            }
        }

        public static void UpdateTarget(string scene, Vector3 footPos, float yaw, float pitch, float crouchT, byte heldState)
        {
            EnsureCreated();

            string safeScene = scene ?? string.Empty;
            float clampedPitch = Mathf.Clamp(WrapAngle180(pitch), -89f, 89f);
            float clampedCrouch = Mathf.Clamp01(crouchT);

            bool shouldSnap = !_hasPose
                || !string.Equals(_targetScene, safeScene, StringComparison.Ordinal)
                || (_currentPos - footPos).sqrMagnitude > SnapDistanceSq;

            _targetScene = safeScene;
            _targetPos = footPos;
            _targetYaw = yaw;
            _targetPitch = clampedPitch;
            _targetCrouchT = clampedCrouch;
            _targetHeldState = heldState;
            _lastPoseRealTime = Time.realtimeSinceStartup;
            _hasPose = true;

            if (shouldSnap)
            {
                _currentPos = footPos;
                _currentYaw = yaw;
                _currentPitch = clampedPitch;
                _currentCrouchT = clampedCrouch;
                ApplyTransform(Time.realtimeSinceStartup);
            }

            UpdateHeldVisual(heldState);
        }

        public static void Tick(float unscaledDt)
        {
            string activeScene = GetActiveSceneName();
            bool sceneChanged = !string.Equals(_lastActiveScene, activeScene, StringComparison.Ordinal);
            if (sceneChanged)
            {
                _lastActiveScene = activeScene;
            }

            bool shouldShow = SessionManager.IsConnected
                && _hasPose
                && !string.IsNullOrEmpty(_targetScene)
                && string.Equals(_targetScene, activeScene, StringComparison.Ordinal)
                && !IsNonPlayScene(activeScene);

            if (!shouldShow)
            {
                Hide();
                return;
            }

            EnsureCreated();
            if (_root == null)
            {
                return;
            }

            if (sceneChanged || _bodyMaterial == null || _accentMaterial == null || _usingFallbackMaterial)
            {
                EnsureNativeMaterials(activeScene);
            }

            float dt = Mathf.Clamp(unscaledDt, 0f, 0.25f);
            float alpha = dt > 0f ? (1f - Mathf.Exp(-SmoothSpeed * dt)) : 1f;

            _currentPos = Vector3.Lerp(_currentPos, _targetPos, alpha);
            _currentYaw = Mathf.LerpAngle(_currentYaw, _targetYaw, alpha);
            _currentPitch = Mathf.Lerp(_currentPitch, _targetPitch, alpha);
            _currentCrouchT = Mathf.Lerp(_currentCrouchT, _targetCrouchT, alpha);

            ApplyTransform(Time.realtimeSinceStartup);
            UpdateHeldVisual(_targetHeldState);

            if (!_root.activeSelf)
            {
                _root.SetActive(true);
            }
            _isVisible = true;
        }

        /// <summary>
        /// Acquires a cloned opaque native material suitable for Obra Dinn's deferred 1-bit pipeline.
        /// Shared helper also used by clue ping beacons.
        /// </summary>
        public static Material AcquireClonedNativeMaterial(string activeScene, out bool isFallback)
        {
            isFallback = false;
            try
            {
                Renderer chosen = FindBestNativeRenderer(activeScene);
                if (chosen != null)
                {
                    Material src = chosen.sharedMaterial;
                    if (src != null)
                    {
                        Material clone = new Material(src);
                        clone.name = "ObraDinnCoop_NativeClone";
                        return clone;
                    }
                }
            }
            catch
            {
            }

            isFallback = true;
            Shader fallback = Shader.Find("Diffuse");
            if (fallback == null)
            {
                fallback = Shader.Find("Standard");
            }
            if (fallback == null)
            {
                fallback = Shader.Find("Unlit/Color");
            }
            Material fbMat = new Material(fallback);
            fbMat.name = "ObraDinnCoop_Fallback";
            if (fbMat.HasProperty("_Color"))
            {
                fbMat.color = new Color(0.85f, 0.85f, 0.8f, 1f);
            }
            return fbMat;
        }

        public static bool IsNonPlayScene(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName))
            {
                return true;
            }
            return string.Equals(sceneName, "Title", StringComparison.Ordinal)
                || string.Equals(sceneName, "Intro", StringComparison.Ordinal)
                || string.Equals(sceneName, "Credits", StringComparison.Ordinal)
                || string.Equals(sceneName, "Tally", StringComparison.Ordinal);
        }

        public static int GetCrewLayer()
        {
            if (_crewLayer < 0)
            {
                int layer = LayerMask.NameToLayer("Crew");
                _crewLayer = layer >= 0 ? layer : 0;
            }
            return _crewLayer;
        }

        public static void PrepareSectionedPrimitive(GameObject go, Material mat)
        {
            if (go == null)
            {
                return;
            }
            go.layer = GetCrewLayer();

            Collider col = go.GetComponent<Collider>();
            if (col != null)
            {
                UnityEngine.Object.DestroyImmediate(col);
            }

            MeshFilter mf = go.GetComponent<MeshFilter>();
            if (mf != null && mf.sharedMesh != null)
            {
                try
                {
                    Mesh cloned = UnityEngine.Object.Instantiate(mf.sharedMesh);
                    cloned.name = mf.sharedMesh.name + "_Sectioned";
                    Sectioner.SectionMesh(cloned, 0);
                    mf.sharedMesh = cloned;
                }
                catch
                {
                }
            }

            Renderer r = go.GetComponent<Renderer>();
            if (r != null)
            {
                r.shadowCastingMode = ShadowCastingMode.Off;
                r.receiveShadows = false;
                if (mat != null)
                {
                    r.sharedMaterial = mat;
                }
            }
        }

        private static void EnsureCreated()
        {
            if (_root != null)
            {
                return;
            }

            string activeScene = GetActiveSceneName();
            EnsureNativeMaterials(activeScene);

            _root = new GameObject(PuppetRootName);
            _root.layer = GetCrewLayer();
            UnityEngine.Object.DontDestroyOnLoad(_root);

            _bodyPivot = new GameObject("BodyPivot").transform;
            _bodyPivot.SetParent(_root.transform, false);
            _bodyPivot.gameObject.layer = GetCrewLayer();

            // Lower greatcoat / boots silhouette
            GameObject coatLower = CreatePart("CoatLower", PrimitiveType.Cylinder, _bodyPivot,
                new Vector3(0f, 0.42f, 0f), Vector3.zero, new Vector3(0.36f, 0.42f, 0.30f), _bodyMaterial);

            // Upper torso
            CreatePart("Torso", PrimitiveType.Capsule, _bodyPivot,
                new Vector3(0f, 1.02f, 0f), Vector3.zero, new Vector3(0.42f, 0.44f, 0.32f), _bodyMaterial);

            // Broad coat shoulders / inspector cape
            CreatePart("Shoulders", PrimitiveType.Cube, _bodyPivot,
                new Vector3(0f, 1.32f, 0f), Vector3.zero, new Vector3(0.56f, 0.22f, 0.30f), _bodyMaterial);

            // Subtle lapel / collar accent
            CreatePart("Collar", PrimitiveType.Cylinder, _bodyPivot,
                new Vector3(0f, 1.44f, 0f), Vector3.zero, new Vector3(0.24f, 0.05f, 0.24f), _accentMaterial);

            // Arms
            CreatePart("ArmLeft", PrimitiveType.Cylinder, _bodyPivot,
                new Vector3(-0.30f, 1.04f, 0.04f), new Vector3(12f, 0f, 8f), new Vector3(0.11f, 0.28f, 0.11f), _bodyMaterial);
            CreatePart("ArmRight", PrimitiveType.Cylinder, _bodyPivot,
                new Vector3(0.30f, 1.06f, 0.10f), new Vector3(28f, 0f, -8f), new Vector3(0.11f, 0.28f, 0.11f), _bodyMaterial);

            // Head & hat pivot
            _headPivot = new GameObject("HeadPivot").transform;
            _headPivot.SetParent(_bodyPivot, false);
            _headPivot.localPosition = new Vector3(0f, 1.50f, 0f);
            _headPivot.gameObject.layer = GetCrewLayer();

            CreatePart("Head", PrimitiveType.Sphere, _headPivot,
                new Vector3(0f, 0.11f, 0f), Vector3.zero, new Vector3(0.26f, 0.29f, 0.26f), _bodyMaterial);

            // Brimmed inspector hat
            CreatePart("HatBrim", PrimitiveType.Cylinder, _headPivot,
                new Vector3(0f, 0.23f, 0f), Vector3.zero, new Vector3(0.46f, 0.02f, 0.44f), _bodyMaterial);
            CreatePart("HatCrown", PrimitiveType.Cylinder, _headPivot,
                new Vector3(0f, 0.32f, 0f), Vector3.zero, new Vector3(0.27f, 0.10f, 0.27f), _bodyMaterial);
            CreatePart("HatBand", PrimitiveType.Cylinder, _headPivot,
                new Vector3(0f, 0.255f, 0f), Vector3.zero, new Vector3(0.285f, 0.02f, 0.285f), _accentMaterial);

            // Forward-facing visor / nose cue on +Z
            CreatePart("Visor", PrimitiveType.Cube, _headPivot,
                new Vector3(0f, 0.12f, 0.135f), Vector3.zero, new Vector3(0.16f, 0.055f, 0.07f), _accentMaterial);

            // Right-hand held item indicators
            _heldRoot = new GameObject("HeldRoot").transform;
            _heldRoot.SetParent(_bodyPivot, false);
            _heldRoot.localPosition = new Vector3(0.32f, 1.06f, 0.32f);
            _heldRoot.gameObject.layer = GetCrewLayer();

            // Book held indicator (thin angled ledger quad-box)
            _heldBook = CreatePart("HeldBook", PrimitiveType.Cube, _heldRoot,
                new Vector3(-0.08f, 0.04f, 0.08f), new Vector3(-28f, -18f, 0f), new Vector3(0.26f, 0.04f, 0.20f), _accentMaterial);

            // Watch held indicator (disc + ring)
            _heldWatch = CreatePart("HeldWatch", PrimitiveType.Sphere, _heldRoot,
                new Vector3(0.02f, 0.10f, 0.12f), Vector3.zero, new Vector3(0.11f, 0.11f, 0.05f), _accentMaterial);

            // Free hand cuff/sphere indicator
            _heldFree = CreatePart("HeldFree", PrimitiveType.Sphere, _heldRoot,
                new Vector3(0f, -0.08f, -0.08f), Vector3.zero, new Vector3(0.08f, 0.08f, 0.08f), _bodyMaterial);

            if (coatLower != null)
            {
                // Keep coatLower used cleanly (silences unused-var warnings on strict compilers)
                coatLower.layer = GetCrewLayer();
            }

            UpdateHeldVisual(_targetHeldState);
            _root.SetActive(false);
        }

        private static GameObject CreatePart(
            string name,
            PrimitiveType primitiveType,
            Transform parent,
            Vector3 localPos,
            Vector3 localEuler,
            Vector3 localScale,
            Material mat)
        {
            GameObject go = GameObject.CreatePrimitive(primitiveType);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localEulerAngles = localEuler;
            go.transform.localScale = localScale;
            PrepareSectionedPrimitive(go, mat);
            return go;
        }

        private static void EnsureNativeMaterials(string activeScene)
        {
            if (_bodyMaterial != null && _accentMaterial != null && !_usingFallbackMaterial &&
                string.Equals(_materialScene, activeScene, StringComparison.Ordinal))
            {
                return;
            }

            bool fallback;
            Material newBody = AcquireClonedNativeMaterial(activeScene, out fallback);
            if (_bodyMaterial != null && !_usingFallbackMaterial && fallback)
            {
                // Keep existing good native material if current scene has none yet.
                UnityEngine.Object.Destroy(newBody);
                return;
            }

            DestroyMaterials();

            _bodyMaterial = newBody;
            _accentMaterial = new Material(_bodyMaterial);
            _accentMaterial.name = "ObraDinnCoop_PuppetAccent";

            // Slightly modulate accent brighter if the native shader honors _Color.
            if (_bodyMaterial.HasProperty("_Color"))
            {
                _bodyMaterial.color = new Color(0.62f, 0.62f, 0.62f, 1f);
            }
            if (_accentMaterial.HasProperty("_Color"))
            {
                _accentMaterial.color = new Color(1f, 1f, 1f, 1f);
            }

            _materialScene = activeScene;
            _usingFallbackMaterial = fallback;

            ReassignMaterialsOnTree();
        }

        private static void ReassignMaterialsOnTree()
        {
            if (_root == null)
            {
                return;
            }
            Renderer[] renderers = _root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null) continue;
                string n = r.gameObject.name;
                bool isAccent = n == "Collar" || n == "HatBand" || n == "Visor" || n == "HeldBook" || n == "HeldWatch";
                r.sharedMaterial = isAccent ? _accentMaterial : _bodyMaterial;
                r.shadowCastingMode = ShadowCastingMode.Off;
                r.receiveShadows = false;
            }
        }

        private static void DestroyMaterials()
        {
            if (_bodyMaterial != null)
            {
                UnityEngine.Object.Destroy(_bodyMaterial);
                _bodyMaterial = null;
            }
            if (_accentMaterial != null)
            {
                UnityEngine.Object.Destroy(_accentMaterial);
                _accentMaterial = null;
            }
            _materialScene = string.Empty;
            _usingFallbackMaterial = false;
        }

        private static Renderer FindBestNativeRenderer(string activeScene)
        {
            int crewLayer = GetCrewLayer();
            Renderer[] all = UnityEngine.Object.FindObjectsOfType<Renderer>();
            if (all == null || all.Length == 0)
            {
                return null;
            }

            Renderer bestCrew = null;
            Renderer bestCorpseOrLantern = null;
            Renderer bestDefault = null;

            for (int i = 0; i < all.Length; i++)
            {
                Renderer r = all[i];
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy)
                {
                    continue;
                }
                if (_root != null && r.transform.IsChildOf(_root.transform))
                {
                    continue;
                }
                if (r.gameObject.name.StartsWith("ObraDinnCoop_", StringComparison.Ordinal))
                {
                    continue;
                }
                if (r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer)
                {
                    continue;
                }
                Material m = r.sharedMaterial;
                if (m == null || m.shader == null)
                {
                    continue;
                }
                if (m.shader.renderQueue >= 2500)
                {
                    continue;
                }
                string shName = m.shader.name ?? string.Empty;
                if (shName.IndexOf("UI", StringComparison.OrdinalIgnoreCase) >= 0
                    || shName.IndexOf("Sky", StringComparison.OrdinalIgnoreCase) >= 0
                    || shName.IndexOf("Particle", StringComparison.OrdinalIgnoreCase) >= 0
                    || shName.IndexOf("Transparent", StringComparison.OrdinalIgnoreCase) >= 0
                    || shName.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0
                    || shName.IndexOf("Debug", StringComparison.OrdinalIgnoreCase) >= 0
                    || shName.IndexOf("Blur", StringComparison.OrdinalIgnoreCase) >= 0
                    || shName.IndexOf("Vapor", StringComparison.OrdinalIgnoreCase) >= 0
                    || shName.IndexOf("Text", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }

                if (r.gameObject.layer == crewLayer)
                {
                    bestCrew = r;
                    break;
                }

                if (bestCorpseOrLantern == null)
                {
                    if (r.GetComponentInParent<Corpse>() != null || r.GetComponentInParent<Lantern>() != null)
                    {
                        bestCorpseOrLantern = r;
                    }
                }

                if (bestDefault == null && r.gameObject.layer == 0)
                {
                    bestDefault = r;
                }
            }

            if (bestCrew != null) return bestCrew;
            if (bestCorpseOrLantern != null) return bestCorpseOrLantern;
            return bestDefault;
        }

        private static void ApplyTransform(float realNow)
        {
            if (_root == null)
            {
                return;
            }
            _root.transform.position = _currentPos;
            _root.transform.rotation = Quaternion.Euler(0f, _currentYaw, 0f);

            float crouchOffset = -0.35f * _currentCrouchT;
            float idleBob = Mathf.Sin(realNow * 2.1f) * 0.012f;

            if (_bodyPivot != null)
            {
                _bodyPivot.localPosition = new Vector3(0f, crouchOffset + idleBob, 0f);
                float crouchScaleY = Mathf.Lerp(1f, 0.78f, _currentCrouchT);
                _bodyPivot.localScale = new Vector3(1f, crouchScaleY, 1f);
            }

            if (_headPivot != null)
            {
                _headPivot.localRotation = Quaternion.Euler(_currentPitch * 0.65f, 0f, 0f);
            }

            if (_heldRoot != null)
            {
                float heldBob = Mathf.Sin(realNow * 4.5f) * 0.015f;
                if (_targetHeldState == 1) // BookOpen
                {
                    _heldRoot.localPosition = new Vector3(0.08f, 1.12f + heldBob * 0.3f, 0.36f);
                }
                else if (_targetHeldState == 2 || _targetHeldState == 3 || _targetHeldState == 4) // Watch
                {
                    float lift = _targetHeldState == 3 ? 0.14f : (_targetHeldState == 4 ? 0.18f : 0.06f);
                    float shake = (_targetHeldState == 3 || _targetHeldState == 4) ? Mathf.Sin(realNow * 28f) * 0.012f : 0f;
                    _heldRoot.localPosition = new Vector3(0.24f + shake, 1.18f + lift + heldBob, 0.36f);
                }
                else
                {
                    _heldRoot.localPosition = new Vector3(0.32f, 1.00f, 0.24f);
                }
            }
        }

        private static void UpdateHeldVisual(byte heldState)
        {
            if (_heldBook != null)
            {
                _heldBook.SetActive(heldState == 1);
            }
            if (_heldWatch != null)
            {
                _heldWatch.SetActive(heldState == 2 || heldState == 3 || heldState == 4);
            }
            if (_heldFree != null)
            {
                _heldFree.SetActive(heldState == 0 || heldState == 5);
            }
        }

        private static float WrapAngle180(float angle)
        {
            while (angle > 180f) angle -= 360f;
            while (angle < -180f) angle += 360f;
            return angle;
        }

        private static string GetActiveSceneName()
        {
            try
            {
                Scene active = SceneManager.GetActiveScene();
                if (active.IsValid())
                {
                    return active.name ?? string.Empty;
                }
            }
            catch
            {
            }
            return string.Empty;
        }
    }
}
