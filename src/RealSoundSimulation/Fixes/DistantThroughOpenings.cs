using System;
using System.Collections.Generic;
using Audio.SpatialSystem;
using RealSoundSimulation.Acoustics;
using RealSoundSimulation.Diagnostics;
using EFT;
using HarmonyLib;
using UnityEngine;

namespace RealSoundSimulation.Fixes
{
    // Setting "9k Distant gunfire through openings" (0.6.8; user, raids 12, 23, 26: SPTBattleAmbience's distant battles are
    // heard through solid walls from their true direction). Applies to the sounds fix 4 handles: placed off the baked sound
    // map (an "invalid" room), here also at least 80 m away - in practice the ambient gunfire mod's fake battles.
    //
    // While you're inside (probe v2's enclosed, smoothed), each such sound:
    //   level      x sqrt(T): T = how much sound from that direction gets in (AcousticProbe.Through): the escaping paths
    //              whose last leg heads towards the source (horizontally; cos^2 lobe), energy-weighted, x6 so open air
    //              = 1, plus the building's build-up for the part that bounces in.
    //   direction  moved, at its own distance, to come from where those paths left the building (their exit points: the
    //              window or door), else from their first leg; the build-up part leans the way the building's sound arrives.
    // Both blend in with how enclosed you are, so outside nothing changes. The game's own loss for these sounds is set to 0
    // (fix 4's doorway-based muffling is replaced). Volume: the game's occlusion volume factor is scaled in
    // BetterSource.UpdateSourceVolume (every frame), remembering what the game set so nothing compounds. Positions and
    // factors are put back when the sound ends, when you switch this off, or when the raid ends. Log: distant.csv.
    internal class DistantThroughOpenings : MonoBehaviour
    {
        private const float MinDistance = 80f;

        private class M
        {
            public BetterSource Src;
            public Vector3 Orig, Written, Dir = Vector3.forward;
            public float Raw = 1f, WrittenF = -1f, Gain = 1f, T = 1f, Seen, NextCalc, Dist;
            public float Agree = 1f, Trust = 1f; public bool Floor; // 0.9.4 steady in open spaces
        }

        private static readonly Dictionary<BetterSource, M> Managed = new Dictionary<BetterSource, M>();
        private static readonly List<BetterSource> Gone = new List<BetterSource>();
        private static float _nextRow;
        public static int Moved, MaxAtOnce;

        public static bool On =>
            Plugin.DistantThroughOpeningsOn.Value && Plugin.OffMapOn.Value && Plugin.AcousticProbeOn.Value && AcousticProbe.Valid;

        public static void Apply(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(BetterSource), nameof(BetterSource.UpdateSourceVolume)),
                prefix: new HarmonyMethod(typeof(DistantThroughOpenings), nameof(VolumePrefix)));
            // 0.6.12: catch them as they start (both PlayAtPoint overloads return the source they started)
            foreach (System.Reflection.MethodInfo mi in typeof(BetterAudio).GetMethods())
                if (mi.Name == nameof(BetterAudio.PlayAtPoint) && mi.ReturnType == typeof(BetterSource))
                    h.Patch(mi, postfix: new HarmonyMethod(typeof(DistantThroughOpenings), nameof(PlayPostfix)));
        }

        // 0.6.12: the onset leak (raid 29: 33 log rows indoors where 9k's gain was under 0.3 but the sound played above 0.3).
        // 9k only took a sound once fix 4's occlusion pass saw its container, a few frames after it started, and the game
        // then eased the volume down from full - so each distant shot began loud, from its true direction. Now a sound
        // started 80 m+ away at a point the room map doesn't know (off the map, the same test as fix 4) is taken in the
        // frame it starts: position and gain set at once, and the volume the game just set scaled by the gain.
        public static int CaughtAtStart;
        public static long SteadyN; public static double TrustSum; // 0.9.4: how far the steady rule let sounds move (summary)
        private const float MaxLiftDeg = 30f, FloorCheckAboveDeg = 8f, FloorCheckM = 30f;
        private static readonly AccessTools.FieldRef<SpatialAudioSystem, AudioRoomStorage> StorageRef =
            AccessTools.FieldRefAccess<SpatialAudioSystem, AudioRoomStorage>("_audioRoomStorage");

        // 80 m+ away at a point the room map doesn't know (off the map): one of ours. Same test at a sound's start
        // (PlayPostfix) and when a managed pooled source turns up somewhere else (a new sound on it, Step).
        private static bool DistantOffMap(Vector3 position)
        {
            if (!MonoBehaviourSingleton<SpatialAudioSystem>.Instantiated) return false;
            SpatialAudioSystem sas = MonoBehaviourSingleton<SpatialAudioSystem>.Instance;
            Transform lt = sas.ListenerTransform;
            if (lt == null || (position - lt.position).sqrMagnitude < MinDistance * MinDistance) return false;
            AudioRoomStorage storage = StorageRef(sas);
            if (storage == null) return false;
            ISpatialAudioRoom r = CountedRay.Room(storage, sas.ListenerCurrentRoom, position);
            return r == null || !r.IsValid; // on the map: the game's own occlusion handles it
        }

        public static int Dropped; // 0.6.13: pooled sources let go because their new sound wasn't one of ours

        private static void PlayPostfix(BetterSource __result, Vector3 position)
        {
            if (__result == null) return;
            try
            {
                if (!On) return;
                Transform lt = Listener() == Vector3.zero ? null : MonoBehaviourSingleton<SpatialAudioSystem>.Instance.ListenerTransform;
                if (lt == null) return;
                if (!DistantOffMap(position))
                {
                    // 0.6.13 (review of 0.6.12): the pool may hand a source we still manage (silent < 0.5 s) to a near or
                    // on-map sound - let it go, or Step would adopt and move it
                    if (Managed.TryGetValue(__result, out M old)) { Release(old); Managed.Remove(__result); Dropped++; }
                    return;
                }
                if (!Managed.TryGetValue(__result, out M m))
                {
                    m = new M { Src = __result };
                    Managed[__result] = m; Moved++;
                    if (Managed.Count > MaxAtOnce) MaxAtOnce = Managed.Count;
                }
                m.Raw = __result.OcclusionVolumeFactor; // the game reset occlusion for this sound
                m.Orig = position; m.Written = position; m.Seen = Time.time; m.NextCalc = 0f; m.WrittenF = -1f;
                Step(m, lt, Enc(), false);
                m.WrittenF = Mathf.Clamp01(m.Raw * m.Gain);
                __result.OcclusionVolumeFactor = m.WrittenF;
                if (__result.source1 != null) __result.source1.volume = Mathf.Clamp01(__result.source1.volume * m.Gain);
                CaughtAtStart++;
            }
            catch (Exception e) { DiagRunner.ReportOnce("9k catch at start", e); }
        }

        internal static float Enc() => float.IsNaN(AmbienceMix.V2Level) ? AcousticProbe.Enclosed : AmbienceMix.V2Indoor;

        public static void Reset()
        {
            foreach (M m in Managed.Values) Release(m);
            Managed.Clear(); Moved = 0; MaxAtOnce = 0; _nextRow = 0f; CaughtAtStart = 0; Dropped = 0; SteadyN = 0; TrustSum = 0;
        }

        // From fix 4's postfix, for a container whose room is invalid (off the map): take its far sources.
        public static void Register(AudioSourceContainer c)
        {
            if (!On || c == null || c._sources == null) return;
            Vector3 l = Listener();
            for (int i = 0; i < c._sources.Count; i++)
            {
                BetterSource b = c._sources[i];
                if (b == null) continue;
                if (Managed.TryGetValue(b, out M m)) { m.Seen = Time.time; continue; }
                if ((b.Position - l).sqrMagnitude < MinDistance * MinDistance) continue;
                Managed[b] = new M { Src = b, Orig = b.Position, Written = b.Position, Seen = Time.time, Raw = b.OcclusionVolumeFactor };
                Moved++;
            }
            if (Managed.Count > MaxAtOnce) MaxAtOnce = Managed.Count;
        }

        // fix 4 asks: do we handle this container's level? (then the game's own loss is 0)
        public static bool Handles(AudioSourceContainer c)
        {
            if (Managed.Count == 0 || c == null || c._sources == null) return false;
            for (int i = 0; i < c._sources.Count; i++) if (c._sources[i] != null && Managed.ContainsKey(c._sources[i])) return true;
            return false;
        }

        private static void VolumePrefix(BetterSource __instance)
        {
            if (Managed.Count == 0 || !Managed.TryGetValue(__instance, out M m)) return;
            float cur = __instance.OcclusionVolumeFactor;
            if (Mathf.Abs(cur - m.WrittenF) > 1e-5f) m.Raw = cur; // the game set a new factor
            m.WrittenF = Mathf.Clamp01(m.Raw * m.Gain);
            __instance.OcclusionVolumeFactor = m.WrittenF;
        }

        private static void Release(M m)
        {
            if (m.Src == null) return;
            if ((m.Src.Position - m.Written).sqrMagnitude < 0.01f) m.Src.Position = m.Orig;
            if (Mathf.Abs(m.Src.OcclusionVolumeFactor - m.WrittenF) < 1e-5f) m.Src.OcclusionVolumeFactor = m.Raw;
        }

        private static Vector3 Listener()
        {
            if (!MonoBehaviourSingleton<SpatialAudioSystem>.Instantiated) return Vector3.zero;
            Transform lt = MonoBehaviourSingleton<SpatialAudioSystem>.Instance.ListenerTransform;
            return lt != null ? lt.position : Vector3.zero;
        }

        private void LateUpdate()
        {
            if (Managed.Count == 0) return;
            try { Tick(); }
            catch (Exception e) { DiagRunner.ReportOnce("9k distant gunfire through openings", e); }
        }

        private static void Tick()
        {
            bool on = On;
            Transform lt = MonoBehaviourSingleton<SpatialAudioSystem>.Instantiated ? MonoBehaviourSingleton<SpatialAudioSystem>.Instance.ListenerTransform : null;
            float enc = Enc();
            bool row = DiagLog.IsOpen && Time.time >= _nextRow;
            if (row) _nextRow = Time.time + 0.25f;
            Gone.Clear();
            foreach (KeyValuePair<BetterSource, M> kv in Managed)
            {
                M m = kv.Value;
                if (m.Src == null || lt == null) { Gone.Add(kv.Key); continue; }
                bool playing = m.Src.source1 != null && m.Src.source1.isPlaying;
                if (!on || (!playing && Time.time - m.Seen > 0.5f)) { Release(m); Gone.Add(kv.Key); continue; }
                int st = Step(m, lt, enc, true);
                if (st < 0) { Release(m); Gone.Add(kv.Key); Dropped++; continue; } // its new sound is not one of ours
                if (st == 0) continue;
                Vector3 trueDir = (m.Orig - lt.position) / m.Dist, dir = (m.Written - lt.position) / m.Dist;
                float w = Mathf.Clamp01(enc);
                if (row)
                {
                    // 0.6.9: what actually leaves the source (raid 28: gunfire heard where our gain was -45 dB)
                    AudioSource a = m.Src.source1;
                    DiagLog.Row("distant.csv", string.Join(",", DiagLog.F(Time.time - DiagRunner.RaidStartTime, "0.00"), m.Src.GetInstanceID().ToString(),
                        DiagLog.F(m.Dist, "0"), DiagLog.F(AcousticProbe.RelAz(lt, trueDir), "0"), DiagLog.F(AcousticProbe.RelAz(lt, dir), "0"),
                        DiagLog.F(m.T), DiagLog.F(m.Gain), DiagLog.F(w), a != null && a.clip != null ? DiagLog.Csv(a.clip.name) : "",
                        DiagLog.F(Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) * Mathf.Rad2Deg, "0"),
                        a != null ? DiagLog.F(a.volume, "0.0000") : "", DiagLog.F(m.Src.OcclusionVolumeFactor, "0.0000"),
                        a != null && a.outputAudioMixerGroup != null ? DiagLog.Csv(a.outputAudioMixerGroup.name) : "",
                        a != null ? DiagLog.F(a.spatialBlend) : "", a != null ? (a.spatialize ? "1" : "0") : "",
                        a != null ? DiagLog.F(a.reverbZoneMix) : "", a != null && a.isPlaying ? "1" : "0",
                        DiagLog.F(m.Agree), DiagLog.F(m.Trust), m.Floor ? "1" : "0"));
                }
            }
            foreach (BetterSource b in Gone) Managed.Remove(b);
        }

        // One sound's position and gain for now. detectNew: a moved pooled source means a new sound on it (its real point).
        // 1 = placed; 0 = skip this frame (too close to place); -1 = a new sound on this pooled source that is not ours (let go)
        private static int Step(M m, Transform lt, float enc, bool detectNew)
        {
            Vector3 cur = m.Src.Position;
            if (detectNew && (cur - m.Written).sqrMagnitude > 0.01f) // a new sound on this pooled source
            {
                if (!DistantOffMap(cur)) return -1; // 0.6.13: near or on the map - not ours
                m.Orig = cur; m.NextCalc = 0f; m.Raw = m.Src.OcclusionVolumeFactor; m.WrittenF = -1f;
            }
            Vector3 rel = m.Orig - lt.position;
            m.Dist = rel.magnitude;
            if (m.Dist < 1f) return 0;
            Vector3 trueDir = rel / m.Dist;
            if (Time.time >= m.NextCalc)
            {
                Vector3 s = new Vector3(trueDir.x, 0f, trueDir.z);
                s = s.sqrMagnitude > 1e-6f ? s.normalized : Vector3.forward;
                if (Plugin.SteadyOpenSpaces.Value)
                {
                    // 0.9.4: averaged per bearing over ~1 s; moved only as far as the paths agree, unless a floor is in the way
                    // (then the sound must come round by the stairs or the edge, whatever the paths say). The floor test only
                    // when the source is more than 8 deg up or down: lower, the line just meets the ground out in the open.
                    m.T = AcousticProbe.ThroughSteady(s, out m.Dir, out m.Agree);
                    m.Floor = Mathf.Abs(trueDir.y) > Mathf.Sin(FloorCheckAboveDeg * Mathf.Deg2Rad) && AcousticProbe.FloorBetween(lt.position, m.Orig, FloorCheckM);
                    m.Trust = m.Floor ? 1f : AcousticProbe.SteadyTrust(m.Agree);
                }
                else { m.T = AcousticProbe.Through(s, out m.Dir); m.Agree = 1f; m.Trust = 1f; m.Floor = false; }
                m.NextCalc = Time.time + 0.1f;
            }
            float w = Mathf.Clamp01(enc);
            Vector3 dir;
            if (Plugin.SteadyOpenSpaces.Value)
            {
                // 0.9.4: never more than 30 deg above or below where it really is (openings above pulled it up to 85 deg, where the
                // ears can't tell left from right)
                dir = Vector3.Slerp(trueDir, LimitHeight(m.Dir, trueDir, MaxLiftDeg), w * m.Trust).normalized;
                if (w > 0.05f) { SteadyN++; TrustSum += m.Trust; }
            }
            else dir = Vector3.Slerp(trueDir, m.Dir, w).normalized;
            m.Gain = Mathf.Lerp(1f, Mathf.Sqrt(Mathf.Clamp01(m.T)), w);
            m.Written = lt.position + dir * m.Dist;
            m.Src.Position = m.Written;
            return 1;
        }

        // 0.9.4: dir's elevation kept within maxDeg of the true direction's, its compass bearing kept
        private static Vector3 LimitHeight(Vector3 dir, Vector3 trueDir, float maxDeg)
        {
            float el = Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) * Mathf.Rad2Deg, tel = Mathf.Asin(Mathf.Clamp(trueDir.y, -1f, 1f)) * Mathf.Rad2Deg;
            float lim = Mathf.Clamp(el, tel - maxDeg, tel + maxDeg);
            if (Mathf.Abs(lim - el) < 0.01f) return dir;
            Vector3 h = new Vector3(dir.x, 0f, dir.z);
            if (h.sqrMagnitude < 1e-6f) h = new Vector3(trueDir.x, 0f, trueDir.z);
            if (h.sqrMagnitude < 1e-6f) return trueDir;
            h.Normalize();
            float r = lim * Mathf.Deg2Rad;
            return h * Mathf.Cos(r) + Vector3.up * Mathf.Sin(r);
        }

        public const string Header ="t,source,distanceM,trueAz,heardAz,transmission,gain,enclosed,clip,heardEl,outVolume,occlFactor,mixer,spatialBlend,spatialize,reverbZoneMix,playing,agree,trust,floorBetween";

        public static string Summary() =>
            $"DISTANT GUNFIRE THROUGH OPENINGS (9k {(Plugin.DistantThroughOpeningsOn.Value ? "ON" : "off")}): sounds handled {Moved} ({CaughtAtStart} caught as they started, {Dropped} pooled sources let go for a near or on-map sound), at once max {MaxAtOnce}" +
            (Plugin.SteadyOpenSpaces.Value && SteadyN > 0 ? $"; steady in open spaces: moved {TrustSum / SteadyN:0.00} of the way on average indoors" : "") + "  (distant.csv)\n";
    }
}
