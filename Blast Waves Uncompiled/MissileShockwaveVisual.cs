// Project:         Daggerfall Unity mod (visual helper)
// Target:          Daggerfall Unity 1.1.1, Unity 2019.4.41f2 (LTS), built-in render pipeline
// File:            MissileShockwaveVisual.cs
// Author:          Enragedbard and Qwen3.8
// License:         MIT
//
// WHAT THIS DOES
// Listens for DaggerfallMissile projectile explosions through the game's own explosion
// event (DaggerfallMissile.OnComplete). When a missile explodes with an area-of-effect
// target type, a temporary shockwave prefab is instantiated at the impact point, scaled
// to match the spell payload's AOE radius, then destroyed after 1.5 seconds.
//
// HOW THE EXPLOSION IS READ (important quirks of DaggerfallMissile in 1.1.1)
//   - DaggerfallMissile.OnComplete is a STATIC, PARAMETERLESS event, raised inside the
//     missile's own Update() on the frame impact is assigned. The handler cannot receive
//     the missile instance, so the handler scans live DaggerfallMissile components in the
//     scene and dedupes by instance id.
//   - "Impact confirmed" is inferred from public, observable side effects the missile
//     applies at impact (see IsImpactConfirmed) because impactDetected is private.
//   - The missile's GameObject survives PostImpactLifespanInSeconds (default 0.6s) after
//     impact, so its transform and ExplosionRadius are readable in the handler.
//   - EffectBundleSettings has no radius field. The AOE radius the payload actually uses
//     is missile.ExplosionRadius, assigned by whatever spawns the missile. Radius resolution
//     therefore uses: external resolver -> per-spell overrides -> missile.ExplosionRadius.
//
// SCALING CONVENTION
// Set prefabBaseRadius to the world-space radius the prefab visually covers at
// localScale = prefabBaseScale. A Unity sphere is 1 unit in diameter, so a sphere
// covering a 1 m radius sits at 0.5 * prefabBaseRadius. localScale is then
// prefabBaseScale * (radius / prefabBaseRadius), so the shockwave visually spans the
// same volume the spell's AOE pass uses (Physics.OverlapSphere with ExplosionRadius).
//
// SETUP
//   1. Author a shockwave prefab (billboard quad, expanding ring, or sphere shell) and
//      assign it to shockwavePrefab, or ship it in the mod bundle and set prefabAssetName.
//   2. Package the mod with the DFU Mod Builder: script as MyMod.cs.txt + manifest, drop
//      into StreamingAssets/Mods. [Invoke(Start)] creates the helper GameObject.
//   3. The helper can also be dropped on any scene GameObject directly for testing.

using UnityEngine;
using System.Collections;
using System.Collections.Generic;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.MagicAndEffects;
using DaggerfallWorkshop.Game.Utility.ModSupport;
using DaggerfallWorkshop.Utility;

namespace MissileShockwaveVisualMod
{
    /// <summary>
    /// Visual helper mod: spawns a temporary shockwave at the impact point of every
    /// area-of-effect DaggerfallMissile explosion, scaled to the payload AOE radius.
    /// </summary>
    [DisallowMultipleComponent]
    public class MissileShockwaveVisual : MonoBehaviour
    {
        #region Serialized configuration

        [Header("Visual prefab")]
        public GameObject shockwavePrefab;                  // Assign the default fallback shockwave prefab here
        public GameObject restorationPrefab;                // Assign a healing prefab here for healing/restoration spells

        public string prefabAssetName = "TestPlane";        // Default fallback prefab fetched from the mod asset bundle
        public bool loadAllBundleAssetsOnStart = false;     // Load whole bundle at Start for faster first spawn

        [Header("Lifetime")]
        public float lifetime = 0.45f;                       // Seconds before the visual is destroyed
        public bool expandOnSpawn = true;                   // Grow from small to target scale
        public float startScaleMultiplier = 0.35f;          // Scale at spawn as a fraction of target scale
        public float expandDuration = 0.15f;                // Seconds spent expanding
        public bool fadeAtEnd = true;                       // Fade opacity out at the tail of the lifetime
        public float fadeDuration = 0.2f;                   // Seconds spent fading

        [Header("Scaling")]
        public float prefabBaseRadius = 1.0f;               // World radius the prefab covers at prefabBaseScale
        public Vector3 prefabBaseScale = Vector3.one;       // Prefab localScale representing prefabBaseRadius
        public float minScale = 0.05f;                      // Per-axis clamp, guards against zero/negative radius
        public float maxScale = 64f;                        // Per-axis clamp, guards against absurd radii

        [Header("Target types treated as area-of-effect")]
        public bool includeAreaAtRange = true;              // Missile explodes on contact (Fire Storm, Torchlight, etc.)
        public bool includeAreaAroundCaster = true;         // AOE resolved instantly around caster (e.g. Paladyn heal)

        [Header("Placement")]
        public bool parentToBestParent = true;              // Parent under current interior/dungeon/location object
        public Vector3 positionOffset = Vector3.zero;       // Fine tune for billboard/quad pivots
        public float spawnYOffset = 0.0f;                   // Vertical offset, useful for ground-hugging rings
        public bool faceCameraY = false;                    // Yaw the prefab to face the main camera
        public bool matchMissileLayer = true;               // Copy the missile's layer so the prefab renders like the missile
        public int fallbackLayer = 0;                       // Layer to use when not copying the missile layer

        [Header("Radius & Visual overrides (payload-driven)")]
        public VisualOverride[] visualOverrides;            // Map specific spells/elements to custom prefabs and radii

        [Header("Debug")]
        public bool logWarnings = true;
        public int maxActiveVisuals = 40;                   // Cap concurrent visuals; oldest is evicted

        #endregion

        #region Fields

        const string logPrefix = "[MissileShockwaveVisual] ";

        // Static mod handle, populated by Init() when loaded through the DFU mod manager
        static Mod mod;

        // Cached prefab loaded from the mod bundle, if prefabAssetName is used
        GameObject bundlePrefab;

        // Missile instance ids already handled, so a shared event fires once per missile
        readonly HashSet<int> processedIds = new HashSet<int>();

        // Instance ids live in the scene from the latest scan, used to prune processedIds
        readonly HashSet<int> liveIds = new HashSet<int>();

        // Queue of live visuals for the concurrency cap
        readonly List<GameObject> activeVisuals = new List<GameObject>();

        bool warnedNoPrefab;

        // Cached shader property ids for fade
        static readonly int ColorID = Shader.PropertyToID("_Color");
        static readonly int AlphaID = Shader.PropertyToID("_Alpha");

        #endregion

        #region Properties

        /// <summary>
        /// Optional external radius resolver. Assign a delegate from another mod to pull
        /// a radius out of a custom spell payload (for example a magic effect setting
        /// keyed on your effect's Key). Return 0 or less to fall back to the missile radius.
        /// </summary>
        public System.Func<DaggerfallMissile, float> radiusResolver;

        /// <summary>
        /// Number of shockwave visuals currently alive.
        /// </summary>
        public int ActiveVisualCount
        {
            get { return activeVisuals.Count; }
        }

        #endregion

        #region Mod setup (DFU mod manager entry point)

        [Invoke(StateManager.StateTypes.Start, 0)]
        public static void Init(InitParams initParams)
        {
            mod = initParams.Mod;

            GameObject go = new GameObject(mod.Title);
            MissileShockwaveVisual helper = go.AddComponent<MissileShockwaveVisual>();

            mod.IsReady = true;
        }

        #endregion

        #region Unity lifecycle

        protected virtual void OnEnable()
        {
            DaggerfallMissile.OnComplete += OnMissileComplete;
        }

        protected virtual void OnDisable()
        {
            // Unsubscribe so a static event never keeps a destroyed helper alive
            DaggerfallMissile.OnComplete -= OnMissileComplete;
        }

        protected virtual void Start()
        {
            if (mod != null)
            {
                if (loadAllBundleAssetsOnStart)
                    mod.LoadAllAssetsFromBundle();

                // 1. Load the default fallback prefab ("TestPlane") if none is assigned
                if (shockwavePrefab == null && !string.IsNullOrEmpty(prefabAssetName))
                    shockwavePrefab = mod.GetAsset<GameObject>(prefabAssetName, false);

                // 2. Load the restoration prefab from the mod bundle (returns null safely if not added yet)
                if (restorationPrefab == null)
                    restorationPrefab = mod.GetAsset<GameObject>("RestorationShockwave", false);

                // 3. Populate elemental overrides from the mod bundle if not already configured in Inspector
                if (visualOverrides == null || visualOverrides.Length == 0)
                {
                    visualOverrides = new VisualOverride[]
                    {
                        new VisualOverride
                        {
                            spellIdentifier = "Fire",
                            customPrefab = mod.GetAsset<GameObject>("FireShockwave", false),
                            radiusOverride = 0f
                        },
                        new VisualOverride
                        {
                            spellIdentifier = "Frost",
                            customPrefab = mod.GetAsset<GameObject>("FrostShockwave", false),
                            radiusOverride = 0f
                        },
                        new VisualOverride
                        {
                            spellIdentifier = "Shock",
                            customPrefab = mod.GetAsset<GameObject>("ShockShockwave", false),
                            radiusOverride = 0f
                        },
                        new VisualOverride
                        {
                            spellIdentifier = "Poison",
                            customPrefab = mod.GetAsset<GameObject>("PoisonShockwave", false),
                            radiusOverride = 0f
                        }
                    };
                }
            }

            if (shockwavePrefab == null && string.IsNullOrEmpty(prefabAssetName) && logWarnings)
                Debug.LogWarning(logPrefix + "No shockwave prefab assigned and no prefabAssetName set. Visuals will not spawn.");
        }

        protected virtual void Update()
        {
            // Keep the active list free of visuals destroyed by scene changes
            if (activeVisuals.Count > 0)
                activeVisuals.RemoveAll(v => v == null);
        }

        #endregion

        #region Explosion event handler

        /// <summary>
        /// Raised by DaggerfallMissile on the frame an impact is assigned. Static and
        /// parameterless, so live missiles are scanned and deduped by instance id.
        /// </summary>
        protected virtual void OnMissileComplete()
        {
            // Snapshot the live missile set
            DaggerfallMissile[] missiles = FindObjectsOfType<DaggerfallMissile>();
            liveIds.Clear();
            for (int i = 0; i < missiles.Length; i++)
            {
                if (missiles[i] != null)
                    liveIds.Add(missiles[i].GetInstanceID());
            }

            // Prune history of missiles that have already been destroyed
            if (processedIds.Count > 0)
                processedIds.RemoveWhere(id => !liveIds.Contains(id));

            // Spawn for every AOE missile that has actually impacted
            for (int i = 0; i < missiles.Length; i++)
            {
                DaggerfallMissile missile = missiles[i];
                if (missile == null)
                    continue;

                int id = missile.GetInstanceID();
                if (processedIds.Contains(id))
                    continue;
                if (!IsAreaOfEffect(missile.TargetType))
                    continue;
                if (!IsImpactConfirmed(missile))
                    continue;

                processedIds.Add(id);
                SpawnShockwave(missile);
            }
        }

        /// <summary>
        /// Area-of-effect target types for this helper.
        /// </summary>
        protected virtual bool IsAreaOfEffect(TargetTypes targetType)
        {
            if (includeAreaAtRange && targetType == TargetTypes.AreaAtRange)
                return true;
            if (includeAreaAroundCaster && targetType == TargetTypes.AreaAroundCaster)
                return true;
            return false;
        }

        /// <summary>
        /// impactDetected is private on DaggerfallMissile, so impact is inferred from
        /// public state the missile applies at impact time.
        /// </summary>
        protected virtual bool IsImpactConfirmed(DaggerfallMissile missile)
        {
            // DoCollision flips the contact sphere to a trigger and rigidbody to kinematic
            SphereCollider sphere = missile.GetComponent<SphereCollider>();
            if (sphere != null && sphere.isTrigger)
                return true;

            // Target entities are collected during the impact pass, before OnComplete is raised
            if (missile.Targets.Length > 0)
                return true;

            // AreaAroundCaster is resolved inside the missile's own Update, its OnComplete
            // only ever fires after DoAreaOfEffect has run, so reaching the event is proof
            if (missile.TargetType == TargetTypes.AreaAroundCaster)
                return true;

            return false;
        }

        #endregion

        #region Radius & Effect resolution

        /// <summary>
        /// Resolves the AOE radius that drives the visual scale.
        /// Order: external resolver, per-spell override by Settings.Tag, override by
        /// Settings.Name, then missile.ExplosionRadius (the radius the payload's spawner
        /// gave the missile, and the radius used by the AOE target pass).
        /// </summary>
        public float ResolveRadius(DaggerfallMissile missile)
        {
            if (missile == null)
                return 1f;

            // 1. External resolver supplied by another mod
            if (radiusResolver != null)
            {
                float resolved = radiusResolver(missile);
                if (resolved > 0f)
                    return resolved;
            }

            // 2. Payload-keyed override
            EntityEffectBundle payload = missile.Payload;
            if (payload != null && visualOverrides != null && visualOverrides.Length > 0)
            {
                string tag = payload.Settings.Tag;
                string spellName = payload.Settings.Name;
                for (int i = 0; i < visualOverrides.Length; i++)
                {
                    VisualOverride entry = visualOverrides[i];
                    if (entry == null || entry.radiusOverride <= 0f)
                        continue;

                    if (string.Equals(entry.spellIdentifier, tag, System.StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(entry.spellIdentifier, spellName, System.StringComparison.OrdinalIgnoreCase))
                    {
                        return entry.radiusOverride;
                    }
                }
            }

            // 3. The missile's own AOE radius
            return Mathf.Max(0.01f, missile.ExplosionRadius);
        }
        string DetectElementFromMissile(DaggerfallMissile missile)
        {
            if (missile == null)
                return string.Empty;

            switch (missile.ElementType)
            {
                case ElementTypes.Fire:
                    return "Fire";
                case ElementTypes.Cold:
                    return "Frost";
                case ElementTypes.Shock:
                    return "Shock";
                case ElementTypes.Poison:
                    return "Poison";
                case ElementTypes.Magic:
                default:
                    return DetectElementFromEffects(missile.Payload);
            }
        }
        /// <summary>
        /// Inspects individual effect keys in a spell bundle (useful for custom Spellmaker spells
        /// where Settings.Tag is often blank) to detect an element or restoration effect.
        /// </summary>
        string DetectElementFromEffects(EntityEffectBundle payload)
        {
            if (payload == null || payload.Settings.Effects == null)
                return string.Empty;

            for (int i = 0; i < payload.Settings.Effects.Length; i++)
            {
                string key = payload.Settings.Effects[i].Key;
                if (string.IsNullOrEmpty(key))
                    continue;

                if (key.IndexOf("Fire", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    return "Fire";
                if (key.IndexOf("Frost", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    return "Frost";
                if (key.IndexOf("Shock", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    return "Shock";
                if (key.IndexOf("Poison", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    return "Poison";
                if (key.IndexOf("Heal", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                    key.IndexOf("Cure", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                    key.IndexOf("Restore", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                    key.IndexOf("Regenerate", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    return "Restoration";
            }

            return string.Empty;
        }

        /// <summary>
        /// Maps a world radius to the prefab localScale that covers it.
        /// </summary>
        public Vector3 ScaleForRadius(float radius)
        {
            float baseRadius = Mathf.Max(0.01f, prefabBaseRadius);
            Vector3 scale = prefabBaseScale * (radius / baseRadius);

            scale.x = Mathf.Clamp(scale.x, minScale, maxScale);
            scale.y = Mathf.Clamp(scale.y, minScale, maxScale);
            scale.z = Mathf.Clamp(scale.z, minScale, maxScale);

            return scale;
        }

        #endregion

        #region Spawning

        /// <summary>
        /// Spawns a shockwave for an exploding missile.
        /// </summary>
        protected virtual void SpawnShockwave(DaggerfallMissile missile)
        {
                        // 1. Start with your default global fallback prefab ("TestPlane") and resolved radius
            GameObject prefab = ResolvePrefab();
            float blastRadius = ResolveRadius(missile);

            string detectedEffect = DetectElementFromMissile(missile);
            EntityEffectBundle payload = missile.Payload;
            string tag = (payload != null && payload.Settings.Tag != null) ? payload.Settings.Tag : string.Empty;
            string spellName = (payload != null && payload.Settings.Name != null) ? payload.Settings.Name : string.Empty;
            bool matchedOverride = false;

            // 2. Check if the spell payload or missile element matches any of your elemental overrides
            if (visualOverrides != null && visualOverrides.Length > 0)
            {
                for (int i = 0; i < visualOverrides.Length; i++)
                {
                    VisualOverride entry = visualOverrides[i];
                    if (entry == null)
                        continue;

                    if ((!string.IsNullOrEmpty(tag) && string.Equals(entry.spellIdentifier, tag, System.StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(spellName) && string.Equals(entry.spellIdentifier, spellName, System.StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(detectedEffect) && string.Equals(entry.spellIdentifier, detectedEffect, System.StringComparison.OrdinalIgnoreCase)))
                    {
                        if (entry.customPrefab != null)
                            prefab = entry.customPrefab;

                        if (entry.radiusOverride > 0f)
                            blastRadius = entry.radiusOverride;

                        matchedOverride = true;
                        break;
                    }
                }
            }

            // 3. Restoration check: swaps to restorationPrefab for healing/curing spells
            if (!matchedOverride && restorationPrefab != null)
            {
                bool isRestorationByEffect = string.Equals(detectedEffect, "Restoration", System.StringComparison.OrdinalIgnoreCase);
                bool isRestorationByName = string.Equals(tag, "Magic", System.StringComparison.OrdinalIgnoreCase) &&
                    (spellName.IndexOf("Heal", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                     spellName.IndexOf("Cure", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                     spellName.IndexOf("Restore", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                     spellName.IndexOf("Stamina", System.StringComparison.OrdinalIgnoreCase) >= 0);

                if (isRestorationByEffect || isRestorationByName)
                {
                    prefab = restorationPrefab;
                }
            }
            if (prefab == null)
            {
                if (!warnedNoPrefab && logWarnings)
                {
                    warnedNoPrefab = true;
                    Debug.LogWarning(logPrefix + "Shockwave prefab unavailable. Assign shockwavePrefab or set prefabAssetName.");
                }
                return;
            }

            Vector3 impactPosition = missile.transform.position + positionOffset;
            impactPosition.y += spawnYOffset;

            // Use the calculated blastRadius for scaling
            Vector3 targetScale = ScaleForRadius(blastRadius);

            GameObject visual = Instantiate(prefab);
            visual.name = prefab.name + " (Shockwave)";

            // Parent inside the current world object so streaming/dungeon culling behaves like the missile
            if (parentToBestParent)
            {
                Transform parent = GetSpawnParent();
                if (parent != null)
                    visual.transform.SetParent(parent, true);
            }

            visual.transform.position = impactPosition;

            if (faceCameraY && Camera.main != null)
            {
                Vector3 dir = Camera.main.transform.forward;
                dir.y = 0f;
                if (dir.sqrMagnitude > 0.0001f)
                    visual.transform.rotation = Quaternion.LookRotation(dir.normalized, Vector3.up);
            }

            // Scale: start small when expanding, otherwise jump straight to the radius scale
            visual.transform.localScale = expandOnSpawn ? targetScale * startScaleMultiplier : targetScale;

            // Match the missile layer so camera culling and masks treat the visual like spell FX
            int layer = matchMissileLayer && missile != null ? missile.gameObject.layer : fallbackLayer;
            SetLayerRecursive(visual, layer);

            // Cap concurrency: evict the oldest visual
            if (activeVisuals.Count >= maxActiveVisuals && activeVisuals.Count > 0)
                DestroyVisual(activeVisuals[0]);

            activeVisuals.Add(visual);

            if (lifetime > 0f)
                StartCoroutine(VisualLifecycle(visual, targetScale));
            else
                DestroyVisual(visual);
        }

        /// <summary>
        /// Public entry point: spawn a shockwave at a position with a given radius,
        /// usable by other mods and custom effects without a missile.
        /// </summary>
        public GameObject SpawnShockwaveAt(Vector3 position, float radius, int layer = -1)
        {
            GameObject prefab = ResolvePrefab();
            if (prefab == null)
                return null;

            GameObject visual = Instantiate(prefab);
            visual.name = prefab.name + " (Shockwave)";
            visual.transform.position = position;
            visual.transform.localScale = ScaleForRadius(radius);

            if (layer >= 0)
                SetLayerRecursive(visual, layer);

            activeVisuals.Add(visual);
            StartCoroutine(VisualLifecycle(visual, visual.transform.localScale));

            return visual;
        }

        #endregion

        #region Lifetime management

        /// <summary>
        /// Expands the visual to its radius scale, fades it out, then destroys it.
        /// Runs on scaled time so visuals pause with the game, matching missile behaviour.
        /// </summary>
        protected virtual IEnumerator VisualLifecycle(GameObject visual, Vector3 targetScale)
        {
            if (visual == null)
                yield break;

            Vector3 startScale = visual.transform.localScale;
            float growTime = expandOnSpawn ? Mathf.Max(0.0001f, expandDuration) : 0f;
            float fadeStart = fadeAtEnd ? Mathf.Max(0f, lifetime - fadeDuration) : lifetime;

            float elapsed = 0f;
            while (elapsed < lifetime)
            {
                if (visual == null)
                    yield break;

                elapsed += Time.deltaTime;

                if (growTime > 0f)
                {
                    float t = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(elapsed / growTime));
                    visual.transform.localScale = Vector3.Lerp(startScale, targetScale, t);
                }

                if (fadeAtEnd && elapsed >= fadeStart)
                {
                    float remaining = Mathf.Max(0.0001f, lifetime - fadeStart);
                    SetAlpha(visual, Mathf.Clamp01(1f - (elapsed - fadeStart) / remaining));
                }

                yield return null;
            }

            DestroyVisual(visual);
        }

        /// <summary>
        /// Destroys a visual and any per-instance materials created for fading.
        /// </summary>
        protected virtual void DestroyVisual(GameObject visual)
        {
            if (visual == null)
                return;

            activeVisuals.Remove(visual);

            // Instance materials created through Renderer.material must be destroyed manually
            Renderer[] renderers = visual.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null && renderers[i].material != null)
                    Destroy(renderers[i].material);
            }

            Destroy(visual);
        }

        void SetAlpha(GameObject visual, float alpha)
        {
            Renderer[] renderers = visual.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null)
                    continue;

                Material m = r.material;
                if (m == null)
                    continue;

                if (m.HasProperty(ColorID))
                {
                    Color c = m.GetColor(ColorID);
                    c.a = alpha;
                    m.SetColor(ColorID, c);
                }
                else if (m.HasProperty(AlphaID))
                {
                    m.SetFloat(AlphaID, alpha);
                }
            }
        }

        #endregion

        #region Helpers

        GameObject ResolvePrefab()
        {
            if (shockwavePrefab != null)
                return shockwavePrefab;

            if (bundlePrefab == null && mod != null && !string.IsNullOrEmpty(prefabAssetName))
                bundlePrefab = mod.GetAsset<GameObject>(prefabAssetName, false);

            return bundlePrefab;
        }

        Transform GetSpawnParent()
        {
            if (GameManager.Instance == null)
                return null;

            try
            {
                return GameObjectHelper.GetBestParent();
            }
            catch (System.Exception ex)
            {
                if (logWarnings)
                    Debug.LogWarning(logPrefix + "GetBestParent unavailable, spawning unparented. " + ex.Message);
                return null;
            }
        }

        static void SetLayerRecursive(GameObject target, int layer)
        {
            Transform[] all = target.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
                all[i].gameObject.layer = layer;
        }

        #endregion

        #region Editor sanity

        protected virtual void OnValidate()
        {
            prefabBaseRadius = Mathf.Max(0.01f, prefabBaseRadius);
            lifetime = Mathf.Max(0f, lifetime);
            minScale = Mathf.Max(0.001f, minScale);
            maxScale = Mathf.Max(minScale, maxScale);
            startScaleMultiplier = Mathf.Clamp(startScaleMultiplier, 0.001f, 1f);
            expandDuration = Mathf.Max(0f, expandDuration);
            fadeDuration = Mathf.Max(0f, Mathf.Min(fadeDuration, lifetime));
        }

        #endregion

        #region Serialized override entry

        /// <summary>
        /// Per-spell or per-element visual and radius override.
        /// </summary>
        [System.Serializable]
        public class VisualOverride
        {
            [Tooltip("The exact Name, Tag, or Element of the DFU spell bundle (e.g., 'Fire', 'Fire Storm', or 'Shock')")]
            public string spellIdentifier;

            [Tooltip("The distinct visual prefab for this element (Fire ring, Frost blast, etc.)")]
            public GameObject customPrefab;

            [Tooltip("Optional: Custom override radius for this specific spell. Set to 0 to use the engine's default.")]
            public float radiusOverride = 0f;
        }

        #endregion
    }
}
