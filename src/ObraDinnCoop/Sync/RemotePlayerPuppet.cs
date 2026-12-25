using System;
using System.Collections.Generic;
using ObraDinnCoop.Net;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace ObraDinnCoop.Sync
{
    /// <summary>
    /// Renders an authentic rigged in-game 1-bit character model for the remote co-op partner.
    /// Primary rig clones the native OneBit/Human full-body character ("body1" under Ferry on Ship)
    /// and reconstructs its 67-bone Maya HumanIK hierarchy directly from sharedMesh.bindposes.
    /// Procedural animations (idle breathing, relaxed arms, walk stride, crouch, head pitch,
    /// logbook reading pose, pocket watch raise/charge pose) all run on Time.realtimeSinceStartup.
    /// Placed strictly on the "Crew" layer with zero colliders and ShadowCastingMode.Off.
    /// </summary>
    public static class RemotePlayerPuppet
    {
        private const string PuppetRootName = "ObraDinnCoop_RemotePlayerPuppet";
        private const float SmoothSpeed = 14f;
        private const float SnapDistanceSq = 36f; // 6 m
        // Balanced close-cull distance: prevents clipping inside partner mesh while staying visible in hallways.
        private const float CloseCullDistance = 0.55f;

        // Bone indices for the 67-bindpose native OneBit/Human skeleton (verified live on Ship).
        private const int B_Hips = 0;
        private const int B_LUpLeg = 1;
        private const int B_LLeg = 2;
        private const int B_LFoot = 3;
        private const int B_LToe = 4;
        private const int B_Spine = 5;
        private const int B_Spine1 = 6;
        private const int B_Spine2 = 7;
        private const int B_LShoulder = 8;
        private const int B_LArm = 9;
        private const int B_LArmRoll = 10;
        private const int B_LForeArm = 11;
        private const int B_LHand = 12;
        private const int B_Neck = 34;
        private const int B_Head = 35;
        private const int B_HeadEnd = 36;
        private const int B_RShoulder = 37;
        private const int B_RArm = 38;
        private const int B_RArmRoll = 39;
        private const int B_RForeArm = 40;
        private const int B_RHand = 41;
        private const int B_RUpLeg = 63;
        private const int B_RLeg = 64;
        private const int B_RFoot = 65;
        private const int B_RToe = 66;
        private const int ExpectedBoneCount = 67;

        private static readonly int[] HumanBoneParents = BuildHumanBoneParents();

        private static int[] BuildHumanBoneParents()
        {
            int[] p = new int[ExpectedBoneCount];
            p[0] = -1; // Hips
            // Left Leg: 1..4
            p[1] = 0; p[2] = 1; p[3] = 2; p[4] = 3;
            // Spine: 5..7
            p[5] = 0; p[6] = 5; p[7] = 6;
            // Left Arm: 8..12
            p[8] = 7; p[9] = 8; p[10] = 9; p[11] = 10; p[12] = 11;
            // Left Fingers: Thumb 13..17, Index 18..21, Middle 22..25, Ring 26..29, Pinky 30..33
            p[13] = 12; p[14] = 13; p[15] = 14; p[16] = 15; p[17] = 16;
            p[18] = 12; p[19] = 18; p[20] = 19; p[21] = 20;
            p[22] = 12; p[23] = 22; p[24] = 23; p[25] = 24;
            p[26] = 12; p[27] = 26; p[28] = 27; p[29] = 28;
            p[30] = 12; p[31] = 30; p[32] = 31; p[33] = 32;
            // Neck & Head: 34..36
            p[34] = 7; p[35] = 34; p[36] = 35;
            // Right Arm: 37..41
            p[37] = 7; p[38] = 37; p[39] = 38; p[40] = 39; p[41] = 40;
            // Right Fingers: Thumb 42..46, Index 47..50, Middle 51..54, Ring 55..58, Pinky 59..62
            p[42] = 41; p[43] = 42; p[44] = 43; p[45] = 44; p[46] = 45;
            p[47] = 41; p[48] = 47; p[49] = 48; p[50] = 49;
            p[51] = 41; p[52] = 51; p[53] = 52; p[54] = 53;
            p[55] = 41; p[56] = 55; p[57] = 56; p[58] = 57;
            p[59] = 41; p[60] = 59; p[61] = 60; p[62] = 61;
            // Right Leg: 63..66
            p[63] = 0; p[64] = 63; p[65] = 64; p[66] = 65;
            return p;
        }

        private static GameObject _root;
        private static GameObject _nativeRigRoot;
        private static GameObject _fallbackRigRoot;
        private static bool _usingNativeRig;

        // Native rigged skeleton state
        private static Transform[] _bones;
        private static Quaternion[] _restCharRot;
        private static Vector3 _hipsRestLocalPos;
        private static float _rigGroundOffsetY;
        private static SkinnedMeshRenderer _nativeSmr;
        private static Mesh _clonedHumanMesh;
        private static Material[] _clonedHumanMaterials;
        private static Mesh _clonedWatchMesh;
        private static Material _clonedWatchMaterial;
        private static bool _triedNativeBuildThisScene;

        // Shared held props (parented to _propAnchorBook / _propAnchorWatch inside active rig)
        private static Transform _propBookRoot;
        private static Transform _propWatchRoot;
        private static bool _watchIsNativeMesh;

        // Procedural textures & materials for fallback rig and open book spread
        private static Texture2D _texDark;
        private static Texture2D _texMid;
        private static Texture2D _texCream;
        private static Material _matDark;
        private static Material _matMid;
        private static Material _matCream;
        private static Material _matFallbackBody;
        private static Material _matFallbackAccent;

        // Fallback rig pivots
        private static Transform _fbBodyPivot;
        private static Transform _fbHeadPivot;
        private static Transform _fbArmLeft;
        private static Transform _fbArmRight;
        private static Transform _fbLegLeft;
        private static Transform _fbLegRight;

        // Pose & animation state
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
        private static float _smoothedSpeed;
        private static float _walkPhase;
        private static int _lastFootstepHalfCycle = -1;
        private static AudioSource _footstepSource;
        private static AudioClip[] _footstepClips;
        private static bool _triedFootstepClips;
        private static float _bookBlend;
        private static float _watchBlend;
        private static bool _isVisible;
        private static bool _isCulledClose;
        private static string _lastActiveScene = string.Empty;
        private static int _crewLayer = -1;
        private static int _nativeBuildAttemptsThisScene;
        private static float _nextNativeBuildRetryAt;
        private static bool _loggedNativeBuildMiss;
        private static bool _isPreloadingNativeRig;
        private static bool _attemptedNativePreload;
        private static string _preloadReturnMomentId = string.Empty;
        private static float _preloadDeadline;

        public static bool IsPreloadingNativeRig { get { return _isPreloadingNativeRig; } }

        public static bool TryStartNativeRigPreload(string targetMomentId)
        {
            if (_usingNativeRig || _isPreloadingNativeRig || _attemptedNativePreload)
            {
                return false;
            }
            if (string.IsNullOrEmpty(targetMomentId) || !targetMomentId.StartsWith("d0", StringComparison.Ordinal))
            {
                return false;
            }
            _attemptedNativePreload = true;
            _isPreloadingNativeRig = true;
            _preloadReturnMomentId = targetMomentId;
            _preloadDeadline = Time.realtimeSinceStartup + 6.0f;
            _nativeBuildAttemptsThisScene = 0;
            _nextNativeBuildRetryAt = 0f;
            Plugin.LogInfo("RemotePlayerPuppet: preloading native OneBit/Human rig from Ship before entering '" + targetMomentId + "'.");
            try
            {
                Monitor.BlackOut(15);
            }
            catch
            {
            }
            using (ApplyGuard.Enter())
            {
                SceneManager.LoadScene("Ship", LoadSceneMode.Single);
            }
            return true;
        }

        public static bool IsVisible { get { return _isVisible && !_isCulledClose; } }
        public static bool IsCulledClose { get { return _isCulledClose; } }
        public static bool IsUsingNativeRig { get { return _usingNativeRig; } }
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
                if (_usingNativeRig && _bones != null && _bones.Length > B_Head && _bones[B_Head] != null)
                {
                    return _bones[B_Head].position + new Vector3(0f, 0.34f, 0f);
                }
                if (_fbHeadPivot != null)
                {
                    return _fbHeadPivot.position + new Vector3(0f, 0.38f, 0f);
                }
                return _currentPos + new Vector3(0f, 1.98f - (_currentCrouchT * 0.38f), 0f);
            }
        }

        private static Vector3 TorsoWorldPosition
        {
            get
            {
                if (_usingNativeRig && _bones != null && _bones.Length > B_Spine2 && _bones[B_Spine2] != null)
                {
                    return _bones[B_Spine2].position;
                }
                return _currentPos + new Vector3(0f, 1.32f - (_currentCrouchT * 0.32f), 0f);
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
            _nativeRigRoot = null;
            _fallbackRigRoot = null;
            _usingNativeRig = false;
            _bones = null;
            _restCharRot = null;
            _nativeSmr = null;
            _propBookRoot = null;
            _propWatchRoot = null;
            _fbBodyPivot = null;
            _fbHeadPivot = null;
            _fbArmLeft = null;
            _fbArmRight = null;
            _fbLegLeft = null;
            _fbLegRight = null;
            _watchIsNativeMesh = false;
            _triedNativeBuildThisScene = false;
            _nativeBuildAttemptsThisScene = 0;
            _nextNativeBuildRetryAt = 0f;
            _loggedNativeBuildMiss = false;
            _isPreloadingNativeRig = false;
            _attemptedNativePreload = false;
            _preloadReturnMomentId = string.Empty;
            _preloadDeadline = 0f;
            _footstepSource = null;
            _footstepClips = null;
            _triedFootstepClips = false;
            DestroyClonedAssets();
        }

        public static void ResetState()
        {
            _hasPose = false;
            _targetScene = string.Empty;
            _targetHeldState = 0;
            _targetCrouchT = 0f;
            _currentCrouchT = 0f;
            _smoothedSpeed = 0f;
            _walkPhase = 0f;
            _lastFootstepHalfCycle = -1;
            _bookBlend = 0f;
            _watchBlend = 0f;
            _lastPoseRealTime = 0f;
            _isCulledClose = false;
            Hide();
        }

        public static void Hide()
        {
            _isVisible = false;
            _isCulledClose = false;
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
                _smoothedSpeed = 0f;
                ApplyTransform(Time.realtimeSinceStartup, 0f);
            }

            UpdateHeldPropVisibility(heldState);
        }

        public static void Tick(float unscaledDt)
        {
            string activeScene = GetActiveSceneName();
            if (_isPreloadingNativeRig)
            {
                try
                {
                    Monitor.BlackOut(10);
                }
                catch
                {
                }
                bool finishPreload = false;
                if (string.Equals(activeScene, "Ship", StringComparison.Ordinal))
                {
                    EnsureCreated();
                    if (TryBuildNativeRigFromScene("Ship"))
                    {
                        _triedNativeBuildThisScene = true;
                        finishPreload = true;
                    }
                }
                if (!finishPreload && Time.realtimeSinceStartup >= _preloadDeadline)
                {
                    Plugin.LogWarning("RemotePlayerPuppet: native rig preload timed out; continuing to '" + _preloadReturnMomentId + "'.");
                    finishPreload = true;
                }
                if (finishPreload)
                {
                    _isPreloadingNativeRig = false;
                    string ret = _preloadReturnMomentId;
                    _preloadReturnMomentId = string.Empty;
                    if (!string.IsNullOrEmpty(ret))
                    {
                        using (ApplyGuard.Enter())
                        {
                            Game.LoadMomentScene(ret);
                        }
                    }
                }
                Hide();
                return;
            }

            bool sceneChanged = !string.Equals(_lastActiveScene, activeScene, StringComparison.Ordinal);
            if (sceneChanged)
            {
                _lastActiveScene = activeScene;
                _triedNativeBuildThisScene = false;
                _nativeBuildAttemptsThisScene = 0;
                _nextNativeBuildRetryAt = 0f;
                _loggedNativeBuildMiss = false;
                _triedFootstepClips = false;
                _footstepClips = null;
            }

            // Try to acquire/hot-swap to the native rigged OneBit/Human character in ANY play scene
            // (including saves that resume directly inside a memory, bypassing Ship).
            if (!_usingNativeRig && !_triedNativeBuildThisScene && !IsNonPlayScene(activeScene))
            {
                float nowRt = Time.realtimeSinceStartup;
                if (nowRt >= _nextNativeBuildRetryAt)
                {
                    EnsureCreated();
                    _nativeBuildAttemptsThisScene++;
                    if (TryBuildNativeRigFromScene(activeScene))
                    {
                        _triedNativeBuildThisScene = true;
                    }
                    else if (_nativeBuildAttemptsThisScene >= 30)
                    {
                        _triedNativeBuildThisScene = true;
                        LogNativeBuildDiagnostic(activeScene);
                    }
                    else
                    {
                        _nextNativeBuildRetryAt = nowRt + 0.5f;
                        if (_nativeBuildAttemptsThisScene == 3 && !_loggedNativeBuildMiss)
                        {
                            _loggedNativeBuildMiss = true;
                            LogNativeBuildDiagnostic(activeScene);
                        }
                    }
                }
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

            float dt = Mathf.Clamp(unscaledDt, 0f, 0.25f);
            float alpha = dt > 0f ? (1f - Mathf.Exp(-SmoothSpeed * dt)) : 1f;

            Vector3 prevPos = _currentPos;
            _currentPos = Vector3.Lerp(_currentPos, _targetPos, alpha);
            _currentYaw = Mathf.LerpAngle(_currentYaw, _targetYaw, alpha);
            _currentPitch = Mathf.Lerp(_currentPitch, _targetPitch, alpha);
            _currentCrouchT = Mathf.Lerp(_currentCrouchT, _targetCrouchT, alpha);

            if (dt > 0.0001f)
            {
                Vector3 delta = _currentPos - prevPos;
                delta.y = 0f;
                float instSpeed = delta.magnitude / dt;
                Vector3 rem = _targetPos - _currentPos;
                rem.y = 0f;
                // Ignore packet-burst spikes and settle cleanly once close to target so limbs never thrash.
                if (instSpeed > 5.5f || rem.sqrMagnitude < 0.0004f)
                {
                    instSpeed = 0f;
                }
                else
                {
                    instSpeed = Mathf.Min(instSpeed, 3.2f);
                }
                float speedAlpha = 1f - Mathf.Exp(-10f * dt);
                _smoothedSpeed = Mathf.Lerp(_smoothedSpeed, instSpeed, speedAlpha);
            }

            ApplyTransform(Time.realtimeSinceStartup, dt);
            UpdateHeldPropVisibility(_targetHeldState);

            // Close-range camera cull to prevent clipping inside partner mesh.
            bool culled = false;
            try
            {
                Player localPl = Player.instance;
                if (localPl != null)
                {
                    Vector3 eye = localPl.eyePos;
                    float dTorso = Vector3.Distance(eye, TorsoWorldPosition);
                    float dHead = Vector3.Distance(eye, HeadWorldPosition - new Vector3(0f, 0.25f, 0f));
                    culled = Mathf.Min(dTorso, dHead) < CloseCullDistance;
                }
            }
            catch
            {
                culled = false;
            }
            _isCulledClose = culled;

            bool wantActive = !culled;
            if (_root.activeSelf != wantActive)
            {
                _root.SetActive(wantActive);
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
                        clone.hideFlags = HideFlags.DontUnloadUnusedAsset;
                        return clone;
                    }
                }
            }
            catch
            {
            }

            isFallback = true;
            Shader fallback = Shader.Find("OneBit/Default");
            if (fallback == null) fallback = Shader.Find("Diffuse");
            if (fallback == null) fallback = Shader.Find("Standard");
            if (fallback == null) fallback = Shader.Find("Unlit/Color");
            Material fbMat = new Material(fallback);
            fbMat.name = "ObraDinnCoop_Fallback";
            fbMat.hideFlags = HideFlags.DontUnloadUnusedAsset;
            EnsurePaletteTextures();
            if (fbMat.HasProperty("_MainTex")) fbMat.mainTexture = _texMid;
            if (fbMat.HasProperty("_Color")) fbMat.color = new Color(0.75f, 0.74f, 0.68f, 1f);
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
                    cloned.hideFlags = HideFlags.DontUnloadUnusedAsset;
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

            EnsurePaletteMaterials();

            _root = new GameObject(PuppetRootName);
            _root.layer = GetCrewLayer();
            UnityEngine.Object.DontDestroyOnLoad(_root);

            BuildFallbackRig();
            BuildHeldProps();

            _root.SetActive(false);

            // Immediately attempt native build if Ship is already loaded.
            string activeScene = GetActiveSceneName();
            if (!IsNonPlayScene(activeScene))
            {
                TryBuildNativeRigFromScene(activeScene);
            }
        }

        private static void EnsurePaletteTextures()
        {
            if (_texDark == null)
            {
                _texDark = MakeSolidTex("ObraDinnCoop_TexDark", new Color(0.14f, 0.14f, 0.13f, 1f));
            }
            if (_texMid == null)
            {
                _texMid = MakeSolidTex("ObraDinnCoop_TexMid", new Color(0.46f, 0.45f, 0.41f, 1f));
            }
            if (_texCream == null)
            {
                _texCream = MakeSolidTex("ObraDinnCoop_TexCream", new Color(0.86f, 0.85f, 0.78f, 1f));
            }
        }

        private static Texture2D MakeSolidTex(string name, Color col)
        {
            Texture2D tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            tex.name = name;
            tex.hideFlags = HideFlags.DontUnloadUnusedAsset;
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Point;
            Color[] pixels = new Color[16];
            for (int i = 0; i < 16; i++) pixels[i] = col;
            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        private static Material MakeOneBitMaterial(string name, Texture2D tex, Color col)
        {
            Shader sh = Shader.Find("OneBit/Default");
            if (sh == null) sh = Shader.Find("Diffuse");
            if (sh == null) sh = Shader.Find("Standard");
            Material m = new Material(sh);
            m.name = name;
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            if (m.HasProperty("_MainTex")) m.mainTexture = tex;
            if (m.HasProperty("_Color")) m.color = col;
            return m;
        }

        private static void EnsurePaletteMaterials()
        {
            EnsurePaletteTextures();
            if (_matDark == null) _matDark = MakeOneBitMaterial("ObraDinnCoop_Dark", _texDark, new Color(0.18f, 0.18f, 0.16f, 1f));
            if (_matMid == null) _matMid = MakeOneBitMaterial("ObraDinnCoop_Mid", _texMid, new Color(0.48f, 0.47f, 0.43f, 1f));
            if (_matCream == null) _matCream = MakeOneBitMaterial("ObraDinnCoop_Cream", _texCream, new Color(0.86f, 0.85f, 0.78f, 1f));
            if (_matFallbackBody == null) _matFallbackBody = MakeOneBitMaterial("ObraDinnCoop_FBBody", _texMid, new Color(0.42f, 0.41f, 0.37f, 1f));
            if (_matFallbackAccent == null) _matFallbackAccent = MakeOneBitMaterial("ObraDinnCoop_FBAccent", _texDark, new Color(0.16f, 0.16f, 0.14f, 1f));
        }

        private static bool TryBuildNativeRigFromScene(string activeScene)
        {
            try
            {
                SkinnedMeshRenderer sourceSmr = FindNativeHumanSourceSmr();
                if (sourceSmr == null || sourceSmr.sharedMesh == null)
                {
                    return false;
                }

                Mesh srcMesh = sourceSmr.sharedMesh;
                Matrix4x4[] bps = srcMesh.bindposes;
                if (bps == null || bps.Length != ExpectedBoneCount)
                {
                    return false;
                }

                // Clone mesh & materials with DontUnloadUnusedAsset so the puppet survives unloading Ship.
                Mesh clonedMesh = UnityEngine.Object.Instantiate(srcMesh);
                clonedMesh.name = "ObraDinnCoop_HumanMesh";
                clonedMesh.hideFlags = HideFlags.DontUnloadUnusedAsset;

                Material[] srcMats = sourceSmr.sharedMaterials;
                if (srcMats == null || srcMats.Length == 0)
                {
                    return false;
                }
                Material[] clonedMats = new Material[srcMats.Length];
                for (int i = 0; i < srcMats.Length; i++)
                {
                    if (srcMats[i] != null)
                    {
                        Material cm = new Material(srcMats[i]);
                        cm.name = "ObraDinnCoop_HumanMat_" + i;
                        cm.hideFlags = HideFlags.DontUnloadUnusedAsset;
                        // Gently lift dark albedo so backlit/shadowed partner silhouettes stay readable in 1-bit.
                        if (cm.HasProperty("_Color"))
                        {
                            cm.color = Color.Lerp(cm.color, new Color(0.92f, 0.91f, 0.85f, 1f), 0.38f);
                        }
                        if (cm.HasProperty("_EmissionColor"))
                        {
                            cm.SetColor("_EmissionColor", new Color(0.08f, 0.08f, 0.07f, 1f));
                        }
                        clonedMats[i] = cm;
                    }
                }

                // Try cloning native static pocket watch mesh from WatchBox on Ship.
                TryCloneNativeWatchMesh();

                int crewLayer = GetCrewLayer();
                GameObject rigRoot = new GameObject("NativeHumanRig");
                rigRoot.layer = crewLayer;
                rigRoot.transform.SetParent(_root.transform, false);

                // Compute ground offset so boot soles rest cleanly at local y = 0.
                _rigGroundOffsetY = -srcMesh.bounds.min.y;
                rigRoot.transform.localPosition = new Vector3(0f, _rigGroundOffsetY, 0f);
                rigRoot.transform.localRotation = Quaternion.identity;
                rigRoot.transform.localScale = Vector3.one;

                // Reconstruct all 67 bones directly from bindposes[i].inverse.
                Transform[] bones = new Transform[ExpectedBoneCount];
                Quaternion[] restCharRot = new Quaternion[ExpectedBoneCount];
                Vector3[] bpWorldPos = new Vector3[ExpectedBoneCount];

                for (int i = 0; i < ExpectedBoneCount; i++)
                {
                    Matrix4x4 inv = bps[i].inverse;
                    Vector3 pos = inv.MultiplyPoint3x4(Vector3.zero);
                    Vector3 up = inv.MultiplyVector(Vector3.up);
                    Vector3 fwd = inv.MultiplyVector(Vector3.forward);
                    if (fwd.sqrMagnitude < 0.0001f) fwd = Vector3.forward;
                    if (up.sqrMagnitude < 0.0001f) up = Vector3.up;
                    Quaternion rot = Quaternion.LookRotation(fwd.normalized, up.normalized);

                    GameObject bGo = new GameObject("Bone_" + i);
                    bGo.layer = crewLayer;
                    Transform bt = bGo.transform;
                    bt.SetParent(rigRoot.transform, false);
                    bt.localPosition = pos;
                    bt.localRotation = rot;
                    bt.localScale = Vector3.one;

                    bones[i] = bt;
                    restCharRot[i] = rot;
                    bpWorldPos[i] = pos;
                }

                // Reparent into exact Maya HumanIK hierarchy while keeping bindpose transforms intact.
                for (int i = 1; i < ExpectedBoneCount; i++)
                {
                    int pi = HumanBoneParents[i];
                    if (pi >= 0 && pi < ExpectedBoneCount)
                    {
                        bones[i].SetParent(bones[pi], true);
                    }
                }

                // Create clean SkinnedMeshRenderer with native mesh & untouched OneBit/Human material.
                GameObject meshGo = new GameObject("BodyMesh");
                meshGo.layer = crewLayer;
                meshGo.transform.SetParent(rigRoot.transform, false);
                meshGo.transform.localPosition = Vector3.zero;
                meshGo.transform.localRotation = Quaternion.identity;
                meshGo.transform.localScale = Vector3.one;

                SkinnedMeshRenderer smr = meshGo.AddComponent<SkinnedMeshRenderer>();
                smr.sharedMesh = clonedMesh;
                smr.sharedMaterials = clonedMats;
                smr.bones = bones;
                smr.rootBone = bones[B_Hips];
                smr.updateWhenOffscreen = true;
                smr.shadowCastingMode = ShadowCastingMode.Off;
                smr.receiveShadows = false;
                smr.localBounds = new Bounds(new Vector3(0f, 1.0f, 0f), new Vector3(4.0f, 4.0f, 4.0f));

                // Commit native rig & hot-swap out fallback rig.
                if (_nativeRigRoot != null)
                {
                    UnityEngine.Object.Destroy(_nativeRigRoot);
                }
                _nativeRigRoot = rigRoot;
                _nativeSmr = smr;
                _bones = bones;
                _restCharRot = restCharRot;
                _hipsRestLocalPos = bones[B_Hips].localPosition;
                _clonedHumanMesh = clonedMesh;
                _clonedHumanMaterials = clonedMats;
                _usingNativeRig = true;

                if (_fallbackRigRoot != null)
                {
                    _fallbackRigRoot.SetActive(false);
                }

                // Upgrade pocket watch prop if we found the native mesh.
                if (_clonedWatchMesh != null && !_watchIsNativeMesh)
                {
                    RebuildWatchPropWithNativeMesh();
                }

                // Apply initial standing pose immediately.
                ApplyNativeRigAnimation(Time.realtimeSinceStartup);
                Plugin.LogInfo("RemotePlayerPuppet: acquired native OneBit/Human rig (" + clonedMesh.vertexCount + " verts, " + ExpectedBoneCount + " bones, watchNative=" + _watchIsNativeMesh + ").");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("RemotePlayerPuppet: native rig build failed safely: " + ex.Message);
                return false;
            }
        }

        private static SkinnedMeshRenderer FindNativeHumanSourceSmr()
        {
            SkinnedMeshRenderer[] all = Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>();
            if (all == null)
            {
                return null;
            }

            SkinnedMeshRenderer bestInScene = null;
            SkinnedMeshRenderer bestAnyAsset = null;
            for (int i = 0; i < all.Length; i++)
            {
                SkinnedMeshRenderer smr = all[i];
                if (smr == null || smr.gameObject == null)
                {
                    continue;
                }
                if (_root != null && smr.transform.IsChildOf(_root.transform))
                {
                    continue;
                }
                Mesh m = smr.sharedMesh;
                if (m == null || m.bindposes == null || m.bindposes.Length != ExpectedBoneCount)
                {
                    continue;
                }
                Material mat = smr.sharedMaterial;
                if (mat == null || mat.shader == null)
                {
                    continue;
                }
                string shName = mat.shader.name ?? string.Empty;
                if (!string.Equals(shName, "OneBit/Human", StringComparison.Ordinal))
                {
                    continue;
                }
                if (smr.gameObject.scene.IsValid())
                {
                    bestInScene = smr;
                    if (string.Equals(smr.gameObject.name, "body1", StringComparison.OrdinalIgnoreCase))
                    {
                        return smr;
                    }
                }
                else if (bestAnyAsset == null)
                {
                    bestAnyAsset = smr;
                }
            }
            return bestInScene != null ? bestInScene : bestAnyAsset;
        }

        private static void LogNativeBuildDiagnostic(string activeScene)
        {
            try
            {
                SkinnedMeshRenderer[] all = Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>();
                int total = all != null ? all.Length : 0;
                int human67 = 0;
                string sample = string.Empty;
                for (int i = 0; i < total; i++)
                {
                    SkinnedMeshRenderer smr = all[i];
                    if (smr == null) continue;
                    int bp = (smr.sharedMesh != null && smr.sharedMesh.bindposes != null) ? smr.sharedMesh.bindposes.Length : -1;
                    string sh = (smr.sharedMaterial != null && smr.sharedMaterial.shader != null) ? smr.sharedMaterial.shader.name : "null";
                    if (bp == ExpectedBoneCount && string.Equals(sh, "OneBit/Human", StringComparison.Ordinal))
                    {
                        human67++;
                    }
                    if (sample.Length < 220)
                    {
                        sample += (sample.Length > 0 ? ", " : "") + smr.name + "(bp=" + bp + ",sh=" + sh + ",sc=" + smr.gameObject.scene.IsValid() + ")";
                    }
                }
                Plugin.LogWarning("RemotePlayerPuppet: native rig not yet found in '" + activeScene + "' (smrTotal=" + total + ", human67=" + human67 + ", sample=[" + sample + "]).");
            }
            catch
            {
            }
        }

        private static void TryCloneNativeWatchMesh()
        {
            if (_clonedWatchMesh != null)
            {
                return;
            }
            try
            {
                WatchBox[] boxes = Resources.FindObjectsOfTypeAll<WatchBox>();
                for (int i = 0; i < boxes.Length; i++)
                {
                    WatchBox wb = boxes[i];
                    if (wb == null || !wb.gameObject.scene.IsValid()) continue;
                    MeshFilter[] mfs = wb.GetComponentsInChildren<MeshFilter>(true);
                    for (int j = 0; j < mfs.Length; j++)
                    {
                        MeshFilter mf = mfs[j];
                        if (mf != null && string.Equals(mf.gameObject.name, "watch", StringComparison.OrdinalIgnoreCase) && mf.sharedMesh != null)
                        {
                            MeshRenderer mr = mf.GetComponent<MeshRenderer>();
                            Material srcMat = mr != null ? mr.sharedMaterial : null;
                            _clonedWatchMesh = UnityEngine.Object.Instantiate(mf.sharedMesh);
                            _clonedWatchMesh.name = "ObraDinnCoop_NativeWatch";
                            _clonedWatchMesh.hideFlags = HideFlags.DontUnloadUnusedAsset;
                            if (srcMat != null)
                            {
                                _clonedWatchMaterial = new Material(srcMat);
                                _clonedWatchMaterial.name = "ObraDinnCoop_NativeWatchMat";
                                _clonedWatchMaterial.hideFlags = HideFlags.DontUnloadUnusedAsset;
                            }
                            return;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static void BuildFallbackRig()
        {
            int crewLayer = GetCrewLayer();
            _fallbackRigRoot = new GameObject("FallbackInvestigatorRig");
            _fallbackRigRoot.layer = crewLayer;
            _fallbackRigRoot.transform.SetParent(_root.transform, false);

            _fbBodyPivot = new GameObject("BodyPivot").transform;
            _fbBodyPivot.SetParent(_fallbackRigRoot.transform, false);
            _fbBodyPivot.gameObject.layer = crewLayer;

            // Distinct dark greatcoat & mid/cream lapels (never flat white).
            _fbLegLeft = new GameObject("LegLeftPivot").transform;
            _fbLegLeft.SetParent(_fbBodyPivot, false);
            _fbLegLeft.localPosition = new Vector3(-0.11f, 0.86f, 0f);
            _fbLegLeft.gameObject.layer = crewLayer;
            CreatePrimitivePart("LegLeftMesh", PrimitiveType.Cube, _fbLegLeft,
                new Vector3(0f, -0.43f, 0f), Vector3.zero, new Vector3(0.14f, 0.84f, 0.16f), _matDark);

            _fbLegRight = new GameObject("LegRightPivot").transform;
            _fbLegRight.SetParent(_fbBodyPivot, false);
            _fbLegRight.localPosition = new Vector3(0.11f, 0.86f, 0f);
            _fbLegRight.gameObject.layer = crewLayer;
            CreatePrimitivePart("LegRightMesh", PrimitiveType.Cube, _fbLegRight,
                new Vector3(0f, -0.43f, 0f), Vector3.zero, new Vector3(0.14f, 0.84f, 0.16f), _matDark);

            // Coat skirt / torso
            CreatePrimitivePart("CoatLower", PrimitiveType.Cube, _fbBodyPivot,
                new Vector3(0f, 0.78f, 0f), Vector3.zero, new Vector3(0.36f, 0.34f, 0.24f), _matFallbackBody);
            CreatePrimitivePart("Torso", PrimitiveType.Cube, _fbBodyPivot,
                new Vector3(0f, 1.16f, 0f), Vector3.zero, new Vector3(0.38f, 0.48f, 0.25f), _matFallbackBody);
            CreatePrimitivePart("CoatCape", PrimitiveType.Cube, _fbBodyPivot,
                new Vector3(0f, 1.32f, 0f), Vector3.zero, new Vector3(0.46f, 0.18f, 0.27f), _matDark);
            CreatePrimitivePart("Cravat", PrimitiveType.Cube, _fbBodyPivot,
                new Vector3(0f, 1.34f, 0.135f), Vector3.zero, new Vector3(0.09f, 0.14f, 0.03f), _matCream);

            // Arms
            _fbArmLeft = new GameObject("ArmLeftPivot").transform;
            _fbArmLeft.SetParent(_fbBodyPivot, false);
            _fbArmLeft.localPosition = new Vector3(-0.26f, 1.34f, 0f);
            _fbArmLeft.gameObject.layer = crewLayer;
            CreatePrimitivePart("ArmLeftMesh", PrimitiveType.Cube, _fbArmLeft,
                new Vector3(0f, -0.26f, 0f), Vector3.zero, new Vector3(0.11f, 0.52f, 0.12f), _matFallbackBody);

            _fbArmRight = new GameObject("ArmRightPivot").transform;
            _fbArmRight.SetParent(_fbBodyPivot, false);
            _fbArmRight.localPosition = new Vector3(0.26f, 1.34f, 0f);
            _fbArmRight.gameObject.layer = crewLayer;
            CreatePrimitivePart("ArmRightMesh", PrimitiveType.Cube, _fbArmRight,
                new Vector3(0f, -0.26f, 0f), Vector3.zero, new Vector3(0.11f, 0.52f, 0.12f), _matFallbackBody);

            // Head & tricorn/brimmed hat
            _fbHeadPivot = new GameObject("HeadPivot").transform;
            _fbHeadPivot.SetParent(_fbBodyPivot, false);
            _fbHeadPivot.localPosition = new Vector3(0f, 1.44f, 0f);
            _fbHeadPivot.gameObject.layer = crewLayer;

            CreatePrimitivePart("Head", PrimitiveType.Cube, _fbHeadPivot,
                new Vector3(0f, 0.12f, 0f), Vector3.zero, new Vector3(0.20f, 0.23f, 0.22f), _matCream);
            CreatePrimitivePart("HatBrim", PrimitiveType.Cube, _fbHeadPivot,
                new Vector3(0f, 0.25f, 0f), Vector3.zero, new Vector3(0.38f, 0.03f, 0.36f), _matDark);
            CreatePrimitivePart("HatCrown", PrimitiveType.Cube, _fbHeadPivot,
                new Vector3(0f, 0.32f, 0f), Vector3.zero, new Vector3(0.23f, 0.13f, 0.23f), _matDark);
            CreatePrimitivePart("HatBand", PrimitiveType.Cube, _fbHeadPivot,
                new Vector3(0f, 0.275f, 0f), Vector3.zero, new Vector3(0.24f, 0.03f, 0.24f), _matMid);
        }

        private static void BuildHeldProps()
        {
            int crewLayer = GetCrewLayer();

            // Open 2-page 1-bit ledger book (dark leather cover + cream open pages + dark spine/ruled lines).
            GameObject bookGo = new GameObject("HeldOpenBook");
            bookGo.layer = crewLayer;
            bookGo.transform.SetParent(_root.transform, false);
            _propBookRoot = bookGo.transform;

            CreatePrimitivePart("CoverLeft", PrimitiveType.Cube, _propBookRoot,
                new Vector3(-0.088f, -0.008f, 0f), new Vector3(0f, 0f, 14f), new Vector3(0.185f, 0.016f, 0.235f), _matDark);
            CreatePrimitivePart("CoverRight", PrimitiveType.Cube, _propBookRoot,
                new Vector3(0.088f, -0.008f, 0f), new Vector3(0f, 0f, -14f), new Vector3(0.185f, 0.016f, 0.235f), _matDark);
            CreatePrimitivePart("PageLeft", PrimitiveType.Cube, _propBookRoot,
                new Vector3(-0.082f, 0.006f, 0f), new Vector3(0f, 0f, 14f), new Vector3(0.165f, 0.016f, 0.215f), _matCream);
            CreatePrimitivePart("PageRight", PrimitiveType.Cube, _propBookRoot,
                new Vector3(0.082f, 0.006f, 0f), new Vector3(0f, 0f, -14f), new Vector3(0.165f, 0.016f, 0.215f), _matCream);
            CreatePrimitivePart("SpineCrease", PrimitiveType.Cube, _propBookRoot,
                new Vector3(0f, -0.004f, 0f), Vector3.zero, new Vector3(0.020f, 0.022f, 0.235f), _matDark);

            // Subtle dark ink ruled lines on open pages for unmistakable readability
            for (int r = 0; r < 3; r++)
            {
                float lz = 0.055f - r * 0.052f;
                CreatePrimitivePart("LineL" + r, PrimitiveType.Cube, _propBookRoot,
                    new Vector3(-0.082f, 0.016f, lz), new Vector3(0f, 0f, 14f), new Vector3(0.12f, 0.004f, 0.010f), _matDark);
                CreatePrimitivePart("LineR" + r, PrimitiveType.Cube, _propBookRoot,
                    new Vector3(0.082f, 0.016f, lz), new Vector3(0f, 0f, -14f), new Vector3(0.12f, 0.004f, 0.010f), _matDark);
            }

            // Pocket watch root (starts as clean faceted 1-bit watch; upgraded to native WatchBox mesh when Ship loads).
            GameObject watchGo = new GameObject("HeldPocketWatch");
            watchGo.layer = crewLayer;
            watchGo.transform.SetParent(_root.transform, false);
            _propWatchRoot = watchGo.transform;

            BuildFallbackWatchVisual();

            _propBookRoot.gameObject.SetActive(false);
            _propWatchRoot.gameObject.SetActive(false);
        }

        private static void BuildFallbackWatchVisual()
        {
            if (_propWatchRoot == null) return;
            ClearChildren(_propWatchRoot);
            CreatePrimitivePart("WatchCase", PrimitiveType.Cylinder, _propWatchRoot,
                Vector3.zero, new Vector3(90f, 0f, 0f), new Vector3(0.095f, 0.018f, 0.095f), _matDark);
            CreatePrimitivePart("WatchDial", PrimitiveType.Cylinder, _propWatchRoot,
                new Vector3(0f, 0f, -0.012f), new Vector3(90f, 0f, 0f), new Vector3(0.072f, 0.010f, 0.072f), _matCream);
            CreatePrimitivePart("WatchHand", PrimitiveType.Cube, _propWatchRoot,
                new Vector3(0f, 0.014f, -0.023f), new Vector3(0f, 0f, -20f), new Vector3(0.008f, 0.032f, 0.005f), _matDark);
            CreatePrimitivePart("WatchCrown", PrimitiveType.Cube, _propWatchRoot,
                new Vector3(0f, 0.058f, 0f), Vector3.zero, new Vector3(0.024f, 0.024f, 0.020f), _matDark);
            _watchIsNativeMesh = false;
        }

        private static void RebuildWatchPropWithNativeMesh()
        {
            if (_propWatchRoot == null || _clonedWatchMesh == null) return;
            ClearChildren(_propWatchRoot);
            int crewLayer = GetCrewLayer();
            GameObject go = new GameObject("NativeWatchMesh");
            go.layer = crewLayer;
            go.transform.SetParent(_propWatchRoot, false);
            go.transform.localPosition = Vector3.zero;
            // Native watch mesh lies flat on XZ with dial facing +Y; rotate so dial faces outward (+Z) & up cleanly.
            go.transform.localEulerAngles = new Vector3(90f, 0f, 0f);
            go.transform.localScale = new Vector3(1.65f, 1.65f, 1.65f);
            MeshFilter mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = _clonedWatchMesh;
            MeshRenderer mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = _clonedWatchMaterial != null ? _clonedWatchMaterial : _matCream;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            _watchIsNativeMesh = true;
        }

        private static void ClearChildren(Transform t)
        {
            for (int i = t.childCount - 1; i >= 0; i--)
            {
                UnityEngine.Object.Destroy(t.GetChild(i).gameObject);
            }
        }

        private static GameObject CreatePrimitivePart(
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

        private static void ApplyTransform(float realNow, float dt)
        {
            if (_root == null)
            {
                return;
            }
            _root.transform.position = _currentPos;
            _root.transform.rotation = Quaternion.Euler(0f, _currentYaw, 0f);

            // Smooth pose blends on unscaled time.
            float wantBook = _targetHeldState == 1 ? 1f : 0f;
            float wantWatch = (_targetHeldState == 2 || _targetHeldState == 3 || _targetHeldState == 4) ? 1f : 0f;
            if (dt > 0f)
            {
                float bAlpha = 1f - Mathf.Exp(-10f * dt);
                _bookBlend = Mathf.Lerp(_bookBlend, wantBook, bAlpha);
                _watchBlend = Mathf.Lerp(_watchBlend, wantWatch, bAlpha);
            }
            else
            {
                _bookBlend = wantBook;
                _watchBlend = wantWatch;
            }

            float walkFactor = Mathf.Clamp01(_smoothedSpeed / 2.2f);
            if (dt > 0f && walkFactor > 0.02f)
            {
                _walkPhase += dt * Mathf.Lerp(4.5f, 8.2f, walkFactor);
                int halfCycle = (int)Mathf.Floor(_walkPhase / Mathf.PI);
                if (halfCycle != _lastFootstepHalfCycle && _smoothedSpeed > 0.35f && _isVisible && !_isCulledClose)
                {
                    _lastFootstepHalfCycle = halfCycle;
                    PlayRemoteFootstep(Mathf.Clamp01(0.32f + walkFactor * 0.25f));
                }
            }
            else if (_smoothedSpeed <= 0.2f)
            {
                _lastFootstepHalfCycle = (int)Mathf.Floor(_walkPhase / Mathf.PI);
            }

            if (_usingNativeRig && _bones != null && _restCharRot != null)
            {
                ApplyNativeRigAnimation(realNow, walkFactor);
            }
            else
            {
                ApplyFallbackRigAnimation(realNow, walkFactor);
            }
        }

        private static void EnsureFootstepAudio()
        {
            if (_root == null)
            {
                return;
            }
            if (_footstepSource == null)
            {
                _footstepSource = _root.GetComponent<AudioSource>();
                if (_footstepSource == null)
                {
                    _footstepSource = _root.AddComponent<AudioSource>();
                }
                _footstepSource.playOnAwake = false;
                _footstepSource.loop = false;
                _footstepSource.spatialBlend = 1.0f;
                _footstepSource.rolloffMode = AudioRolloffMode.Linear;
                _footstepSource.minDistance = 1.5f;
                _footstepSource.maxDistance = 18.0f;
                _footstepSource.dopplerLevel = 0f;
            }
            if (_triedFootstepClips)
            {
                return;
            }
            _triedFootstepClips = true;
            try
            {
                Player pl = Player.instance;
                if (pl == null)
                {
                    _triedFootstepClips = false;
                    return;
                }
                Strider strider = pl.GetComponent<Strider>();
                if (strider == null || strider.surfaceSpecs == null || strider.surfaceSpecs.Count == 0)
                {
                    _triedFootstepClips = false;
                    return;
                }
                List<AudioClip> clips = new List<AudioClip>();
                Strider.SurfaceSpec preferred = null;
                for (int i = 0; i < strider.surfaceSpecs.Count; i++)
                {
                    Strider.SurfaceSpec sp = strider.surfaceSpecs[i];
                    if (sp != null && sp.stepClips != null && sp.stepClips.Count > 0)
                    {
                        if (string.Equals(sp.id, "default", StringComparison.OrdinalIgnoreCase))
                        {
                            preferred = sp;
                            break;
                        }
                        if (preferred == null)
                        {
                            preferred = sp;
                        }
                    }
                }
                if (preferred != null && preferred.stepClips != null)
                {
                    for (int i = 0; i < preferred.stepClips.Count; i++)
                    {
                        if (preferred.stepClips[i] != null) clips.Add(preferred.stepClips[i]);
                    }
                }
                if (clips.Count > 0)
                {
                    _footstepClips = clips.ToArray();
                    Plugin.LogInfo("RemotePlayerPuppet: acquired " + _footstepClips.Length + " spatial footstep clip(s).");
                }
            }
            catch
            {
            }
        }

        private static void PlayRemoteFootstep(float volume)
        {
            EnsureFootstepAudio();
            if (_footstepSource == null || _footstepClips == null || _footstepClips.Length == 0)
            {
                return;
            }
            try
            {
                AudioClip clip = _footstepClips[UnityEngine.Random.Range(0, _footstepClips.Length)];
                if (clip != null)
                {
                    _footstepSource.pitch = UnityEngine.Random.Range(0.92f, 1.08f);
                    _footstepSource.PlayOneShot(clip, volume);
                }
            }
            catch
            {
            }
        }

        private static void ApplyNativeRigAnimation(float realNow)
        {
            ApplyNativeRigAnimation(realNow, 0f);
        }

        /// <summary>
        /// Sets a bone's localRotation such that its rotation delta in character space (_rigRoot)
        /// relative to its parent's current orientation equals charDelta.
        /// </summary>
        private static void SetBoneCharDelta(int idx, Quaternion charDelta)
        {
            int pIdx = HumanBoneParents[idx];
            if (pIdx < 0)
            {
                _bones[idx].localRotation = charDelta * _restCharRot[idx];
            }
            else
            {
                _bones[idx].localRotation = Quaternion.Inverse(_restCharRot[pIdx]) * charDelta * _restCharRot[idx];
            }
        }

        private static void ApplyNativeRigAnimation(float realNow, float walkFactor)
        {
            // Reset all bones to exact bindpose rest before applying procedural deltas.
            for (int i = 0; i < ExpectedBoneCount; i++)
            {
                SetBoneCharDelta(i, Quaternion.identity);
            }

            float crouch = _currentCrouchT;
            float breath = Mathf.Sin(realNow * 2.1f);
            float swing = Mathf.Sin(_walkPhase);
            float swingAbs = Mathf.Abs(swing);

            // Hips: subtle step bob, breathing settle, and crouch drop.
            float stepBob = swingAbs * 0.032f * walkFactor;
            float crouchDrop = crouch * 0.34f;
            float idleDrop = 0.015f; // slight knee softness so legs never look locked rigid
            _bones[B_Hips].localPosition = _hipsRestLocalPos + new Vector3(0f, stepBob - crouchDrop - idleDrop, 0f);

            // Torso / Spine twist & idle breathing
            float torsoTwist = -swing * 6f * walkFactor;
            float spinePitch = 2.0f + crouch * 14f + breath * 1.1f;
            SetBoneCharDelta(B_Hips, Quaternion.Euler(0f, torsoTwist * 0.45f, 0f));
            SetBoneCharDelta(B_Spine, Quaternion.Euler(spinePitch * 0.45f, -torsoTwist * 0.3f, 0f));
            SetBoneCharDelta(B_Spine1, Quaternion.Euler(spinePitch * 0.35f + breath * 0.7f, -torsoTwist * 0.25f, 0f));
            SetBoneCharDelta(B_Spine2, Quaternion.Euler(spinePitch * 0.2f, -torsoTwist * 0.2f, 0f));

            // Head tracking (clamped pitch) + subtle breathing counter
            float headPitch = Mathf.Clamp(_currentPitch, -45f, 45f);
            if (_bookBlend > 0.05f)
            {
                headPitch = Mathf.Lerp(headPitch, Mathf.Max(headPitch, 22f), _bookBlend * 0.75f);
            }
            SetBoneCharDelta(B_Neck, Quaternion.Euler(headPitch * 0.35f, 0f, 0f));
            SetBoneCharDelta(B_Head, Quaternion.Euler(headPitch * 0.65f, 0f, 0f));

            // Legs: natural narrow stance + walk stride + crouch bend.
            // Rest legs angle slightly outward (~8 deg from vertical), so pull them gently inward toward vertical.
            float lLegSwing = swing * 26f * walkFactor;
            float rLegSwing = -swing * 26f * walkFactor;
            float lKneeWalk = Mathf.Max(0f, -swing) * 32f * walkFactor;
            float rKneeWalk = Mathf.Max(0f, swing) * 32f * walkFactor;

            float crouchThigh = crouch * 46f;
            float crouchKnee = crouch * 62f;

            // Character-space rotation: -X swings hanging leg (-Y) FORWARD (+Z), +X bends knee BACK (-Z).
            Quaternion lUpDelta = Quaternion.Euler(-(lLegSwing + crouchThigh + 2f), 0f, 6.5f);
            Quaternion rUpDelta = Quaternion.Euler(-(rLegSwing + crouchThigh + 2f), 0f, -6.5f);
            SetBoneCharDelta(B_LUpLeg, lUpDelta);
            SetBoneCharDelta(B_LLeg, Quaternion.Euler(lKneeWalk + crouchKnee + 4f, 0f, -2f));
            SetBoneCharDelta(B_LFoot, Quaternion.Euler((lLegSwing * 0.35f) - (crouch * 16f) - 2f, 0f, -4.5f));

            SetBoneCharDelta(B_RUpLeg, rUpDelta);
            SetBoneCharDelta(B_RLeg, Quaternion.Euler(rKneeWalk + crouchKnee + 4f, 0f, 2f));
            SetBoneCharDelta(B_RFoot, Quaternion.Euler((rLegSwing * 0.35f) - (crouch * 16f) - 2f, 0f, 4.5f));

            // Arms driven via exact character-space target directions (FromToRotation)
            // so left/right/forward/up are 100% unambiguous regardless of Maya bone axes.
            float breathShoulder = breath * 1.1f;
            SetBoneCharDelta(B_LShoulder, Quaternion.Euler(0f, 0f, breathShoulder));
            SetBoneCharDelta(B_RShoulder, Quaternion.Euler(0f, 0f, -breathShoulder));

            float armSwingFwd = -swing * 0.36f * walkFactor;

            // Relaxed arms lowered cleanly alongside the torso with slight natural elbow bend.
            Vector3 lArmRelaxDir = new Vector3(-0.18f, -0.97f, 0.06f + armSwingFwd).normalized;
            Vector3 lForeRelaxDir = new Vector3(-0.10f, -0.91f, 0.34f + armSwingFwd * 0.6f).normalized;
            Vector3 rArmRelaxDir = new Vector3(0.18f, -0.97f, 0.06f - armSwingFwd).normalized;
            Vector3 rForeRelaxDir = new Vector3(0.10f, -0.91f, 0.34f - armSwingFwd * 0.6f).normalized;

            // Logbook reading pose (heldState == 1): both arms tucked near ribs holding open ledger at chest height.
            Vector3 lArmBookDir = new Vector3(-0.12f, -0.82f, 0.56f).normalized;
            Vector3 lForeBookDir = new Vector3(0.36f, 0.12f, 0.92f).normalized;
            Vector3 rArmBookDir = new Vector3(0.12f, -0.82f, 0.56f).normalized;
            Vector3 rForeBookDir = new Vector3(-0.36f, 0.12f, 0.92f).normalized;

            // Pocket watch pose (heldState == 2/3/4): right arm raised forward holding native watch up clearly.
            float chargeExtra = (_targetHeldState == 3 || _targetHeldState == 4) ? 1f : 0f;
            float tremor = chargeExtra > 0f ? Mathf.Sin(realNow * 32f) * 0.025f : 0f;
            Vector3 rArmWatchDir = new Vector3(0.28f + tremor, -0.38f + chargeExtra * 0.14f, 0.88f).normalized;
            Vector3 rForeWatchDir = new Vector3(-0.08f + tremor, 0.52f + chargeExtra * 0.12f, 0.85f).normalized;

            Vector3 lArmDir = Vector3.Slerp(lArmRelaxDir, lArmBookDir, _bookBlend).normalized;
            Vector3 lForeDir = Vector3.Slerp(lForeRelaxDir, lForeBookDir, _bookBlend).normalized;

            Vector3 rArmDir = Vector3.Slerp(rArmRelaxDir, rArmBookDir, _bookBlend).normalized;
            Vector3 rForeDir = Vector3.Slerp(rForeRelaxDir, rForeBookDir, _bookBlend).normalized;
            rArmDir = Vector3.Slerp(rArmDir, rArmWatchDir, _watchBlend).normalized;
            rForeDir = Vector3.Slerp(rForeDir, rForeWatchDir, _watchBlend).normalized;

            Quaternion lArmWorldDelta = Quaternion.FromToRotation(Vector3.left, lArmDir);
            Quaternion lForeWorldDelta = Quaternion.FromToRotation(Vector3.left, lForeDir);
            Quaternion rArmWorldDelta = Quaternion.FromToRotation(Vector3.right, rArmDir);
            Quaternion rForeWorldDelta = Quaternion.FromToRotation(Vector3.right, rForeDir);

            SetBoneCharDelta(B_LArm, lArmWorldDelta);
            SetBoneCharDelta(B_LForeArm, Quaternion.Inverse(lArmWorldDelta) * lForeWorldDelta);
            SetBoneCharDelta(B_RArm, rArmWorldDelta);
            SetBoneCharDelta(B_RForeArm, Quaternion.Inverse(rArmWorldDelta) * rForeWorldDelta);

            // Natural inward curl toward palm (rest left fingers point -X, right fingers point +X).
            float fingerCurl = 26f;
            for (int f = 18; f <= 33; f++)
            {
                int localStep = (f - 18) % 4;
                if (localStep < 3) SetBoneCharDelta(f, Quaternion.Euler(0f, 0f, fingerCurl));
            }
            for (int f = 47; f <= 62; f++)
            {
                int localStep = (f - 47) % 4;
                if (localStep < 3) SetBoneCharDelta(f, Quaternion.Euler(0f, 0f, -fingerCurl));
            }

            // Position held props accurately relative to the animated hands in _root space.
            if (_propBookRoot != null)
            {
                Vector3 lHandLocal = _root.transform.InverseTransformPoint(_bones[B_LHand].position);
                Vector3 rHandLocal = _root.transform.InverseTransformPoint(_bones[B_RHand].position);
                Vector3 mid = (lHandLocal + rHandLocal) * 0.5f;
                _propBookRoot.localPosition = mid + new Vector3(0f, 0.04f + breath * 0.004f, 0.03f);
                // Slightly open & gently tilted so both pages and leather cover read clearly from front and side.
                _propBookRoot.localEulerAngles = new Vector3(14f, 0f, 0f);
            }

            if (_propWatchRoot != null)
            {
                Vector3 rHandLocal = _root.transform.InverseTransformPoint(_bones[B_RHand].position);
                float shakeX = chargeExtra > 0f ? Mathf.Sin(realNow * 34f) * 0.012f : 0f;
                float shakeY = chargeExtra > 0f ? Mathf.Cos(realNow * 29f) * 0.009f : 0f;
                _propWatchRoot.localPosition = rHandLocal + new Vector3(shakeX, 0.04f + shakeY + breath * 0.004f, 0.05f);
                _propWatchRoot.localEulerAngles = new Vector3(0f, 12f, 0f);
            }
        }

        private static void ApplyFallbackRigAnimation(float realNow, float walkFactor)
        {
            float crouch = _currentCrouchT;
            float breath = Mathf.Sin(realNow * 2.1f) * 0.012f;
            float swing = Mathf.Sin(_walkPhase);
            float stepBob = Mathf.Abs(swing) * 0.03f * walkFactor;

            if (_fbBodyPivot != null)
            {
                _fbBodyPivot.localPosition = new Vector3(0f, -crouch * 0.30f + breath + stepBob, 0f);
            }
            if (_fbHeadPivot != null)
            {
                _fbHeadPivot.localRotation = Quaternion.Euler(Mathf.Clamp(_currentPitch * 0.65f, -45f, 45f), 0f, 0f);
            }
            if (_fbLegLeft != null)
            {
                _fbLegLeft.localRotation = Quaternion.Euler(-swing * 26f * walkFactor - crouch * 20f, 0f, 0f);
            }
            if (_fbLegRight != null)
            {
                _fbLegRight.localRotation = Quaternion.Euler(swing * 26f * walkFactor - crouch * 20f, 0f, 0f);
            }
            if (_fbArmLeft != null)
            {
                float pitch = Mathf.Lerp(swing * 20f * walkFactor, -58f, _bookBlend);
                _fbArmLeft.localRotation = Quaternion.Euler(pitch, Mathf.Lerp(0f, 18f, _bookBlend), 0f);
            }
            if (_fbArmRight != null)
            {
                float pitch = -swing * 20f * walkFactor;
                pitch = Mathf.Lerp(pitch, -58f, _bookBlend);
                pitch = Mathf.Lerp(pitch, -78f, _watchBlend);
                float yaw = Mathf.Lerp(0f, -18f, _bookBlend);
                _fbArmRight.localRotation = Quaternion.Euler(pitch, yaw, 0f);
            }

            if (_propBookRoot != null)
            {
                _propBookRoot.localPosition = new Vector3(0f, 1.12f - crouch * 0.25f + breath, 0.38f);
                _propBookRoot.localEulerAngles = new Vector3(-34f, 0f, 0f);
            }
            if (_propWatchRoot != null)
            {
                float chargeExtra = (_targetHeldState == 3 || _targetHeldState == 4) ? 1f : 0f;
                float shake = chargeExtra > 0f ? Mathf.Sin(realNow * 32f) * 0.012f : 0f;
                _propWatchRoot.localPosition = new Vector3(0.24f + shake, 1.38f - crouch * 0.25f + breath, 0.42f);
                _propWatchRoot.localEulerAngles = new Vector3(-12f, 18f, 0f);
            }
        }

        private static void UpdateHeldPropVisibility(byte heldState)
        {
            if (_propBookRoot != null)
            {
                bool showBook = heldState == 1;
                if (_propBookRoot.gameObject.activeSelf != showBook)
                {
                    _propBookRoot.gameObject.SetActive(showBook);
                }
            }
            if (_propWatchRoot != null)
            {
                bool showWatch = heldState == 2 || heldState == 3 || heldState == 4;
                if (_propWatchRoot.gameObject.activeSelf != showWatch)
                {
                    _propWatchRoot.gameObject.SetActive(showWatch);
                }
            }
        }

        private static void DestroyClonedAssets()
        {
            if (_clonedHumanMesh != null) { UnityEngine.Object.Destroy(_clonedHumanMesh); _clonedHumanMesh = null; }
            if (_clonedHumanMaterials != null)
            {
                for (int i = 0; i < _clonedHumanMaterials.Length; i++)
                {
                    if (_clonedHumanMaterials[i] != null) UnityEngine.Object.Destroy(_clonedHumanMaterials[i]);
                }
                _clonedHumanMaterials = null;
            }
            if (_clonedWatchMesh != null) { UnityEngine.Object.Destroy(_clonedWatchMesh); _clonedWatchMesh = null; }
            if (_clonedWatchMaterial != null) { UnityEngine.Object.Destroy(_clonedWatchMaterial); _clonedWatchMaterial = null; }
            if (_matDark != null) { UnityEngine.Object.Destroy(_matDark); _matDark = null; }
            if (_matMid != null) { UnityEngine.Object.Destroy(_matMid); _matMid = null; }
            if (_matCream != null) { UnityEngine.Object.Destroy(_matCream); _matCream = null; }
            if (_matFallbackBody != null) { UnityEngine.Object.Destroy(_matFallbackBody); _matFallbackBody = null; }
            if (_matFallbackAccent != null) { UnityEngine.Object.Destroy(_matFallbackAccent); _matFallbackAccent = null; }
            if (_texDark != null) { UnityEngine.Object.Destroy(_texDark); _texDark = null; }
            if (_texMid != null) { UnityEngine.Object.Destroy(_texMid); _texMid = null; }
            if (_texCream != null) { UnityEngine.Object.Destroy(_texCream); _texCream = null; }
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
