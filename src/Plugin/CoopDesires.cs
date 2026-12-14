using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using RebirthClient.Common.Campaign;
using RebirthClient.Common.Campaign.Definitions;
using RebirthClient.Gameplay;
using RebirthClient.Gameplay.Controllers;
using RebirthCommon.Engine;

namespace StageTourEnhanced
{
    /// Local co-op Tour: every extra player gets their own crowd goals that suit their instrument.
    /// Each extra player's engine runs against a copy of the Tour whose goal list is theirs alone,
    /// so progress is tracked per player. Goals anyone completes count toward the song's rewards.
    internal static class CoopDesires
    {
        private enum Kind { Guitar, Drums, Vocals }

        private sealed class Extra
        {
            public int Slot;
            public string Label;
            public Kind Kind;
            public Tour Clone;
            public List<CrowdDesire> Desires = new();
            public bool Shown;
        }

        private static IntPtr _manager;
        private static int _initCount;
        private static readonly List<Extra> _extras = new();
        private static Tour _realTour;
        private static Extra _pending;

        // Goals that work for any instrument (they use score, streak, crowd or Stage Power, not guitar note types).
        private static readonly HashSet<string> DrumSafe = new()
        {
            "DesireHighScore", "DesireMaxOverhit", "DesireMaxStreakBreaks", "DesireMaximumCrowd", "DesireMinimumCrowd",
            "DesireNoteStreakInSong", "DesireNotesHitInStagePower", "DesireScoreWithStagePower", "DesireScoreWithoutStagePower",
            "DesireStagePowerNoteHit", "DesireStagePowerPhraseHits", "DesireTotalNotesHitSuccessfully",
        };
        // Singing is scored per phrase, so only goals driven by crowd energy, phrase streaks and Stage Power phrases apply.
        private static readonly HashSet<string> VocalSafe = new()
        {
            "DesireMaximumCrowd", "DesireMinimumCrowd", "DesireNoteStreakInSong", "DesireMaxStreakBreaks", "DesireStagePowerPhraseHits",
        };

        public static void Init(Harmony harmony)
        {
            var awake = AccessTools.Method(typeof(GameplayManager), "Awake");
            if (awake != null) harmony.Patch(awake, prefix: new HarmonyMethod(typeof(CoopDesires), nameof(AwakePrefix)));

            foreach (var t in new[] { typeof(FiveFretController), typeof(FourLaneDrumsController), typeof(VocalsController) })
            {
                var m = AccessTools.DeclaredMethod(t, "Initialize");
                if (m == null) { Plugin.L.LogWarning($"CoopDesires: {t.Name}.Initialize missing"); continue; }
                harmony.Patch(m,
                    prefix: new HarmonyMethod(typeof(CoopDesires), nameof(InitPrefix)),
                    postfix: new HarmonyMethod(typeof(CoopDesires), nameof(InitPostfix)),
                    finalizer: new HarmonyMethod(typeof(CoopDesires), nameof(InitFinalizer)));
            }

            var post = AccessTools.Method(typeof(Tour), "ApplyPostSongProgression");
            if (post != null) harmony.Patch(post, prefix: new HarmonyMethod(typeof(CoopDesires), nameof(ProgressionPrefix)));
            else Plugin.L.LogWarning("CoopDesires: reward hook missing");
        }

        private static void AwakePrefix(GameplayManager __instance)
        {
            _manager = __instance.Pointer;
            _initCount = 0;
            _extras.Clear();
        }

        private static TourContainer Container() => RebirthClient.Common.GlobalVariables.Campaign?._tourContainer;

        private static void InitPrefix(PlayerController __instance, GameplayManager manager, RebirthClient.Common.Players.Player player)
        {
            _pending = null;
            try
            {
                if (!TourSync.Enabled.Value || manager == null || manager.Pointer != _manager) return;
                if (!manager.IsCampaignMode) return;
                var container = Container();
                var real = container?._Tour_k__BackingField;
                if (real == null) return;

                // Online, other players' highways are shown here too. Their goals are tracked on their own
                // PC, so give their highway none (otherwise it took the Tour's goals, which then never moved).
                if (player != null && player.TryCast<RebirthClient.Common.Players.LocalPlayer>() == null)
                {
                    var empty = CloneTour(real);
                    empty._CrowdDesires_k__BackingField = new Il2CppSystem.Collections.Generic.List<CrowdDesire>();
                    empty._rngIndicesPersistent = CopyDict(real._rngIndicesPersistent);
                    empty._rngIndicesPerVenue = CopyDict(real._rngIndicesPerVenue);
                    empty._rngIndicesPerSong = CopyDict(real._rngIndicesPerSong);
                    _realTour = real;
                    container._Tour_k__BackingField = empty;
                    return;
                }

                int slot = _initCount++;
                if (slot == 0) return; // the first player here plays the Tour's own goals

                var clone = CloneTour(real);
                clone._CrowdDesires_k__BackingField = new Il2CppSystem.Collections.Generic.List<CrowdDesire>();
                // Own random-number state, so rolling this player's goals doesn't change the real Tour's future rolls.
                clone._rngIndicesPersistent = CopyDict(real._rngIndicesPersistent);
                clone._rngIndicesPerVenue = CopyDict(real._rngIndicesPerVenue);
                clone._rngIndicesPerSong = CopyDict(real._rngIndicesPerSong);
                _realTour = real;
                container._Tour_k__BackingField = clone;
                _pending = new Extra
                {
                    Slot = slot,
                    Label = "P" + (slot + 1),
                    Kind = __instance.TryCast<VocalsController>() != null ? Kind.Vocals
                         : __instance.TryCast<FourLaneDrumsController>() != null ? Kind.Drums : Kind.Guitar,
                    Clone = clone,
                };
            }
            catch (Exception e) { Plugin.L.LogWarning("CoopDesires prefix: " + e); Restore(); _pending = null; }
        }

        private static void InitPostfix(PlayerController __instance)
        {
            var extra = _pending;
            Restore();
            _pending = null;
            if (extra == null) return;
            try
            {
                var data = TrackDataFor(__instance, extra.Kind);
                int count = Math.Max(1, _realTour?._CrowdDesires_k__BackingField?.Count ?? 3);
                Populate(extra, data, count);
                _extras.Add(extra);
                Plugin.L.LogInfo($"Co-op Tour: {extra.Label} ({extra.Kind}) goals: " +
                                 string.Join(", ", extra.Desires.Select(d => d.GetIl2CppType().Name)));
            }
            catch (Exception e) { Plugin.L.LogWarning("CoopDesires goals: " + e); }
        }

        private static Exception InitFinalizer(Exception __exception)
        {
            Restore();
            return __exception;
        }

        private static Il2CppSystem.Collections.Generic.List<CrowdDesire> _hiddenDesires;
        private static Tour _hiddenFrom;

        private static void Restore()
        {
            if (_hiddenFrom != null)
            {
                try { _hiddenFrom._CrowdDesires_k__BackingField = _hiddenDesires; } catch { }
                _hiddenFrom = null;
                _hiddenDesires = null;
            }
            if (_realTour == null) return;
            var c = Container();
            if (c != null) c._Tour_k__BackingField = _realTour;
            _realTour = null;
        }

        // goals

        private static CampaignTrackData TrackDataFor(PlayerController pc, Kind kind)
        {
            CampaignTrackData data = null;
            if (kind == Kind.Guitar) data = pc.TryCast<FiveFretController>()?._engine?.GetConfig()?.TrackData;
            else if (kind == Kind.Drums) data = pc.TryCast<FourLaneDrumsController>()?._engine?.GetConfig()?.TrackData;
            if (data != null) return data;

            data = new CampaignTrackData();
            if (kind == Kind.Vocals)
            {
                var v = pc.Chart?.LeadVocals;
                data._TotalNotes_k__BackingField = Math.Max(1, CountOf(v?._VocalPhrases_1_k__BackingField));
                int power = CountOf(v?._PowerPhrases_k__BackingField);
                data._TotalStagePowerPhrases_k__BackingField = power;
                data._TotalSoloPhrases_k__BackingField = 0;
            }
            return data;
        }

        private static int CountOf(Il2CppObjectBase nativeList)
        {
            if (nativeList == null) return 0;
            var p = nativeList.GetType().GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
            return p != null ? Convert.ToInt32(p.GetValue(nativeList)) : 0;
        }

        private static void Populate(Extra extra, CampaignTrackData data, int count)
        {
            var defs = AllDefinitions();
            var allowed = extra.Kind switch { Kind.Vocals => VocalSafe, Kind.Drums => DrumSafe, _ => null };
            var flag = extra.Kind == Kind.Drums ? CampaignTypeFlag.Beats : CampaignTypeFlag.Shred;

            var taken = new HashSet<string>();
            foreach (var d in _realTour?._CrowdDesires_k__BackingField?.ToArray() ?? Array.Empty<CrowdDesire>())
                if (d != null) taken.Add(d._Id_k__BackingField ?? "");

            var tour = new ITour(extra.Clone.Pointer);
            var candidates = new List<(CrowdDesire desire, string cls, bool native)>();
            foreach (var def in defs)
            {
                try
                {
                    bool native = (def._ApplicableCampaignTypes_k__BackingField & flag) != 0;
                    var desire = ActorFactory.CreatePopulatedCrowdDesire(def, data, tour);
                    if (desire == null || !desire.IsValid()) continue;
                    var cls = desire.GetIl2CppType().Name;
                    if (allowed != null && !allowed.Contains(cls)) continue;
                    if (allowed == null && !native) continue;
                    candidates.Add((desire, cls, native));
                }
                catch { /* a definition that can't be built for this chart is simply skipped */ }
            }

            var rng = new Random(unchecked((int)DateTime.Now.Ticks) ^ extra.Slot * 7919);
            var order = candidates
                .OrderByDescending(c => c.native ? 1 : 0)
                .ThenBy(c => taken.Contains(c.desire._Id_k__BackingField ?? "") ? 1 : 0)
                .ThenBy(_ => rng.Next())
                .ToList();
            var usedClasses = new HashSet<string>();
            foreach (var c in order)
            {
                if (extra.Desires.Count >= count) break;
                if (!usedClasses.Add(c.cls)) continue;
                extra.Desires.Add(c.desire);
                extra.Clone._CrowdDesires_k__BackingField.Add(c.desire);
            }
        }

        private static List<CrowdDesireDefinition> AllDefinitions()
        {
            var seen = new HashSet<IntPtr>();
            var list = new List<CrowdDesireDefinition>();
            void AddFrom(CampaignDefinitionsConfig cfg)
            {
                var defs = cfg?._crowdDesires;
                if (defs == null) return;
                foreach (var d in defs.ToArray())
                    if (d != null && seen.Add(d.Pointer)) list.Add(d);
            }
            AddFrom(RebirthClient.Common.GlobalVariables.Campaign?._Config_k__BackingField);
            foreach (var cfg in UnityEngine.Resources.FindObjectsOfTypeAll<CampaignDefinitionsConfig>()) AddFrom(cfg);
            return list;
        }

        // rewards

        private static void ProgressionPrefix(ref int desiresCompleted)
        {
            try
            {
                if (_extras.Count == 0) return;
                int extra = _extras.Sum(e => e.Desires.Count(d => d != null && d.IsCompleted()));
                if (extra <= 0) return;
                Plugin.L.LogInfo($"Co-op Tour: band members completed {extra} more goal(s).");
                desiresCompleted += extra;
            }
            catch (Exception e) { Plugin.L.LogWarning("CoopDesires rewards: " + e.Message); }
        }

        // HUD

        private static int _frame;

        public static void Tick()
        {
            if (_extras.Count == 0 || ++_frame % 15 != 0) return;
            if (_extras.All(e => e.Shown)) return;
            try
            {
                var container = UnityEngine.Object.FindObjectOfType<RebirthClient.Gameplay.HUD.Campaign.CrowdDesireProgressContainer>();
                if (container == null || !container._IsStarted_k__BackingField) return;
                var prefab = container._crowdDesireProgressViewPrefab;
                if (prefab == null) return;
                foreach (var e in _extras.Where(x => !x.Shown))
                {
                    e.Shown = true;
                    foreach (var d in e.Desires)
                    {
                        var view = UnityEngine.Object.Instantiate(prefab, container.transform);
                        view.Initialize(d);
                        var text = view._goalDescriptionText;
                        if (text != null) text.text = $"<color=#FFD24A>{e.Label}</color>  {text.text}";
                    }
                }
                Plugin.L.LogInfo("Co-op Tour: added the band's goals to the HUD.");
            }
            catch (Exception ex) { Plugin.L.LogWarning("CoopDesires HUD: " + ex.Message); foreach (var e in _extras) e.Shown = true; }
        }

        // tour copy

        private static Il2CppSystem.Collections.Generic.Dictionary<string, int> CopyDict(Il2CppSystem.Collections.Generic.Dictionary<string, int> src)
        {
            var dst = new Il2CppSystem.Collections.Generic.Dictionary<string, int>();
            if (src == null) return dst;
            foreach (var kv in src) dst[kv.Key] = kv.Value;
            return dst;
        }

        private static Tour CloneTour(Tour src)
        {
            var dst = new Tour();
            foreach (var f in typeof(Tour).GetFields(BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (!f.Name.StartsWith("NativeFieldInfoPtr_")) continue;
                var name = f.Name.Substring("NativeFieldInfoPtr_".Length);
                var p = typeof(Tour).GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (p == null || !p.CanRead || !p.CanWrite || p.GetIndexParameters().Length != 0) continue;
                try { p.SetValue(dst, p.GetValue(src)); }
                catch (Exception e) { Plugin.L.LogWarning($"CoopDesires: couldn't copy Tour.{name}: {e.Message}"); }
            }
            return dst;
        }
    }
}
