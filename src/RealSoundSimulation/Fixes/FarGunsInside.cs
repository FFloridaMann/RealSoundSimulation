using System;
using System.Collections.Generic;
using Audio.SpatialSystem;
using RealSoundSimulation.Acoustics;
using RealSoundSimulation.Diagnostics;
using HarmonyLib;
using UnityEngine;

namespace RealSoundSimulation.Fixes
{
    // 0.9.4 "Far guns inside" (user, 16 Nov 2026, Customs raid_20261116_164211 marks 4-7: deep inside a first floor, two floors
    // above, bot fights 150-180 m out "heard through the walls"). The bots were NOT out of the game's range: firing raises a
    // gun's container to 500 m and the game computed its route. But its route cost (PropagationJob.GetRouteCostAndDistance)
    // is per-opening bend + traversal cost plus (1 - straight/path) x 0.35 - and a detour through a door is nothing next to
    // 160 m, so the propagation came out 0.16 falling to 0.006: open air, while you stood deep inside.
    //
    // When the shooter is outdoors and you are in an indoor room (not the same room), 30-80 m away and beyond, this works out
    // how much outside sound from the shooter's direction actually reaches your spot and raises the score the game smooths to
    // at least that. The game's own muffled mixer, low-pass, volume, and 6.1's opening direction and dulling then follow.
    //   T        probe v2: escaping paths whose exit faces the shooter (AcousticProbe.ThroughSteady), open air = 1
    //   thin     + EnclosureProbe.ThinShare x "thin walls let through": planks and sheet metal pass sound, concrete doesn't
    //   loss dB  = -10 log10(T + thin part), + "building in the way dB" when a ray from the best exit to the shooter is blocked
    //            (a window facing the fight with a building across the street)
    //   score    = loss / "full muffle at dB", x distance blend (game alone up to "blend from", ours in full past "blend to")
    //            x how enclosed you are; the game's own score is used when it is higher.
    //   volume   the game's strongest muffling is only about -4.4 dB, so ours also lowers the level, up to "extra quieter dB"
    //            at full score: the game's occlusion volume factor is scaled in BetterSource.UpdateSourceVolume, remembering
    //            what the game set so nothing compounds (as 9k does).
    // The game's stored score is put back right after it is read, so its own job results are never changed. Log: farguns.csv.
    //
    // Shooter inside another building (user, 17 Nov 2026, raid_20261117_104631 mark 4: a bot 108 m out stepped into a building
    // and its shots jumped from fully muffled to the game's 0.35). The game's best route between the two rooms tells which
    // case it is: it passes outdoors = another building (handled), it stays indoors = your building (left to the game, step 4).
    // Walking that route from the shooter's end gives the opening where the shot leaves their building (aimed at instead of
    // the shooter, for your openings and the building-in-the-way ray) and the doorways it passes before it.
    //   shooter dB = "shooter in a building dB" + "each room further in dB" x doorways inside + closure x 12 dB (closed doors)
    //   score      = your side (as above, x how enclosed you are) + shooter dB / "full muffling at dB", x distance blend
    internal static partial class FarGunsInside
    {
        public const string Header = "t,container,dist,enc,T,thin,barrier,lossDb,ours,distW,target,game,applied,gainDb,shooterIn,rooms,closure,shooterDb";

        private class G
        {
            public float Target, Gain = 1f, NextCalc, NextRay, NextRow, T = 1f, Thin, LossDb, Ours, DistW, Enc, Dist;
            public bool Barrier; public float Seen, LastHit = -100f, BarrierF, LastStep;
            // 0.9.4 shooter in another building: the game's route, read every 0.5 s and kept 3 s while it can't be read
            public bool ShooterIn, SameBuilding; public int Rooms; public float SClosure, ShooterDb, RouteAt = -100f, NextRoute; public Vector3 Exit;
            // 0.9.4 step 3, both outdoors (FarGunsInside.Outdoors.cs)
            public bool Outdoor, ODirect, OHas, ODropHeld; public int OVia, OThin; public float ONext, OSmooth, OLossDb, ODetour, OLast, ONextRow;
        }

        // shooter side: a closed door (closure 1) adds this on top of the doorway itself; the shooter side never adds more than MaxShooterDb
        private const float ClosedDoorDb = 12f, MaxShooterDb = 40f, RouteKeepS = 3f;
        public static long OtherBuildingFrames, SameBuildingFrames, NoRouteFrames; public static double ShooterDbSum;

        // One ray skims roof edges and flips blocked/clear every test; a hit holds "blocked" this long, and the loss fades over FadeS.
        private const float HoldS = 2f, FadeS = 1f;

        private class V { public float Raw = 1f, WrittenF = -1f, Gain = 1f, Seen; }

        private static readonly Dictionary<AudioSourceContainer, G> Gs = new Dictionary<AudioSourceContainer, G>();
        private static readonly Dictionary<BetterSource, V> Vols = new Dictionary<BetterSource, V>();
        private static readonly List<BetterSource> GoneV = new List<BetterSource>();
        private static readonly List<AudioSourceContainer> GoneG = new List<AudioSourceContainer>();
        private static readonly HashSet<SpatialAudioOccluder> Players = new HashSet<SpatialAudioOccluder>();
        private static readonly AccessTools.FieldRef<SpatialAudioSystem, Dictionary<int, SoundOcclusionProcessor>> ProcessorsRef =
            AccessTools.FieldRefAccess<SpatialAudioSystem, Dictionary<int, SoundOcclusionProcessor>>("_registeredPlayerProcessors");
        private static float _nextPlayers, _nextSweep;
        private static G _lastG; // this call's result, for the loose-shot pass in the postfix

        public static int Barriers, BarrierTests; public static long RaisedFrames; public static double GameSum, AppliedSum, GainDbSum;

        private static bool On => Plugin.FarGunsInsideOn.Value && Plugin.AcousticProbeOn.Value && AcousticProbe.Valid;

        public static void Apply(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(CombinedSpatialAudioOccluder), nameof(CombinedSpatialAudioOccluder.OnUpdateOcclusionEffects)),
                prefix: new HarmonyMethod(typeof(FarGunsInside), nameof(Prefix)), postfix: new HarmonyMethod(typeof(FarGunsInside), nameof(Postfix)));
            h.Patch(AccessTools.Method(typeof(BetterSource), nameof(BetterSource.UpdateSourceVolume)),
                prefix: new HarmonyMethod(typeof(FarGunsInside), nameof(VolumePrefix)));
            ApplyOutdoors(h);
        }

        public static void Reset()
        {
            foreach (KeyValuePair<BetterSource, V> kv in Vols) Release(kv.Key, kv.Value);
            Vols.Clear(); Gs.Clear(); Players.Clear(); _nextPlayers = _nextSweep = 0f;
            Barriers = BarrierTests = 0; RaisedFrames = 0; GameSum = AppliedSum = GainDbSum = 0;
            OtherBuildingFrames = SameBuildingFrames = NoRouteFrames = 0; ShooterDbSum = 0;
            ResetOutdoors();
        }

        private static void Prefix(CombinedSpatialAudioOccluder __instance, AudioSourceContainer sourceContainer, out float __state)
        {
            __state = -1f;
            Disarm(); _lastG = null;
            try
            {
                if (sourceContainer == null || !(__instance._propagationCalculator is ParallelSoundPropagationCalculator calc)) return;
                bool on = On, onOut = OnOut;
                if (!on && !onOut && Vols.Count == 0) return;
                if (!MonoBehaviourSingleton<SpatialAudioSystem>.Instantiated) return;
                SpatialAudioSystem sas = MonoBehaviourSingleton<SpatialAudioSystem>.Instance;
                Sweep();
                if (!IsPlayer(sas, __instance)) return;
                G g = Step(sas, sourceContainer, __instance, on, onOut);
                SetGain(sourceContainer, g != null ? g.Gain : 1f);
                _lastG = g;
                if (g != null && g.Outdoor) { Arm(__instance, sourceContainer, g); return; }
                if (g == null || g.Target <= 0f) return;
                float game = calc._propagationScore;
                if (g.Target > game + 1e-4f)
                {
                    __state = game;
                    calc._propagationScore = g.Target;
                    RaisedFrames++; GameSum += game; AppliedSum += g.Target; GainDbSum += 20f * Mathf.Log10(Mathf.Max(g.Gain, 1e-4f));
                }
                Row(sourceContainer, g, game, Mathf.Max(game, g.Target));
            }
            catch (Exception e) { DiagRunner.ReportOnce("far guns inside", e); }
        }

        private static void Postfix(CombinedSpatialAudioOccluder __instance, AudioSourceContainer sourceContainer, float __state)
        {
            OutdoorsPostfix();
            G lg = _lastG; _lastG = null;
            ApplyLoose(__instance, sourceContainer, lg);
            if (__state < 0f) return;
            if (__instance._propagationCalculator is ParallelSoundPropagationCalculator calc) calc._propagationScore = __state;
        }

        // Only players' (bots') containers: their sounds are the guns, steps and voices this is about.
        private static bool IsPlayer(SpatialAudioSystem sas, SpatialAudioOccluder occ)
        {
            if (Time.time >= _nextPlayers)
            {
                _nextPlayers = Time.time + 1f;
                Players.Clear();
                Dictionary<int, SoundOcclusionProcessor> procs = ProcessorsRef(sas);
                if (procs != null) foreach (SoundOcclusionProcessor p in procs.Values) if (p?._occluder != null) Players.Add(p._occluder);
            }
            return Players.Contains(occ);
        }

        // This container's target score and gain for now (recomputed every 0.1 s); null = not ours.
        private static G Step(SpatialAudioSystem sas, AudioSourceContainer c, CombinedSpatialAudioOccluder occ, bool on, bool onOut)
        {
            if (!Gs.TryGetValue(c, out G g)) { g = new G(); Gs[c] = g; }
            float now = Time.time;
            g.Seen = now;
            if (now < g.NextCalc) return g;
            g.NextCalc = now + 0.1f;
            g.Target = 0f; g.Gain = 1f; g.Ours = 0f; g.DistW = 0f; g.ShooterDb = 0f; g.Outdoor = false;
            Transform lt = sas.ListenerTransform;
            ISpatialAudioRoom lr = sas.ListenerCurrentRoom, sr = c.CurrentAudioRoom;
            if (lt == null || lr == null || !lr.IsValid) { g.OHas = false; return g; }
            if (lr.IsOutdoor) return onOut ? StepOutdoors(sas, c, g, lt, sr, now) : g;  // you outside: step 3 (both outdoors) only
            g.OHas = false;
            if (!on || sr == null || !sr.IsValid) return g;
            if (sas.IsSourceInListenerRoom(c)) return g;
            Vector3 rel = c.CurrentPosition - lt.position;
            g.Dist = rel.magnitude;
            g.DistW = Mathf.InverseLerp(Plugin.FarGunsBlendFromM.Value, Mathf.Max(Plugin.FarGunsBlendFromM.Value + 1f, Plugin.FarGunsBlendToM.Value), g.Dist);
            if (g.DistW <= 0f) return g;
            float enc = DistantThroughOpenings.Enc();
            g.Enc = float.IsNaN(enc) ? 0f : Mathf.Clamp01(enc);
            if (g.Enc <= 0f) return g;

            // Shooter inside: only another building (the game's best route passes outdoors). The shot leaves through the first
            // opening to outdoors on their side, so that is where it comes from, and every doorway before it adds loss.
            g.ShooterIn = !sr.IsOutdoor;
            Vector3 aim = c.CurrentPosition;
            if (g.ShooterIn)
            {
                if (!Plugin.FarGunsShooterInOn.Value) return g;
                if (now >= g.NextRoute)
                {
                    g.NextRoute = now + 0.5f;
                    PortalRoutes.Result rr = PortalRoutes.Read(sas, c, occ, lt.position);
                    if (rr.Found)
                    {
                        g.RouteAt = now; g.SameBuilding = !rr.ViaOutdoor;
                        if (rr.ViaOutdoor) { g.Rooms = rr.ShooterInner; g.SClosure = rr.ShooterClosure; g.Exit = rr.ShooterExit; }
                    }
                }
                if (now - g.RouteAt > RouteKeepS) { NoRouteFrames++; return g; }   // no route read lately: leave it to the game
                if (g.SameBuilding) { SameBuildingFrames++; return g; }            // step 4, not designed yet
                OtherBuildingFrames++;
                g.ShooterDb = Mathf.Min(MaxShooterDb, Plugin.FarGunsShooterExitDb.Value + g.Rooms * Plugin.FarGunsShooterRoomDb.Value + g.SClosure * ClosedDoorDb);
                ShooterDbSum += g.ShooterDb;
                aim = g.Exit;
                rel = aim - lt.position;
            }

            Vector3 s = new Vector3(rel.x, 0f, rel.z);
            s = s.sqrMagnitude > 1e-6f ? s.normalized : Vector3.forward;
            g.T = Mathf.Clamp01(AcousticProbe.ThroughSteady(s, out Vector3 _, out float _));
            float thin = EnclosureProbe.ThinShare;
            g.Thin = float.IsNaN(thin) ? 0f : Mathf.Clamp01(thin);
            float through = Mathf.Clamp01(g.T + g.Thin * Plugin.FarGunsThinWalls.Value);
            g.LossDb = -10f * Mathf.Log10(Mathf.Max(through, 1e-4f));

            // what's outside the opening: one ray from the best exit to the shooter, every 0.5 s
            if (now >= g.NextRay)
            {
                g.NextRay = now + 0.5f;
                if (AcousticProbe.BestExitToward(s, out Vector3 exit))
                {
                    BarrierTests++;
                    Vector3 o = exit + s * 0.3f + Vector3.up * 0.3f, d = aim + Vector3.up * 0.5f - o;
                    float len = d.magnitude;
                    int mask = sas.OcclusionSettings != null ? sas.OcclusionSettings.commonSettings.occlusionLayerMask.value : Physics.DefaultRaycastLayers;
                    if (len > 3f && CountedRay.Raycast(o, d / len, out RaycastHit hit, len - 2f, mask, QueryTriggerInteraction.Ignore) && hit.distance > 1.5f)
                    { g.LastHit = now; Barriers++; }
                }
            }
            g.Barrier = now - g.LastHit < HoldS;
            float dt = Mathf.Clamp(now - g.LastStep, 0f, 0.5f); g.LastStep = now;
            g.BarrierF = Mathf.MoveTowards(g.BarrierF, g.Barrier ? 1f : 0f, dt / FadeS);
            g.LossDb += g.BarrierF * Plugin.FarGunsBarrierDb.Value;

            // your side scaled by how enclosed you are (as before); the shooter's building adds its loss on top in full
            float full = Mathf.Max(1f, Plugin.FarGunsFullDb.Value);
            g.Ours = Mathf.Clamp01(Mathf.Clamp01(g.LossDb / full) * g.Enc + g.ShooterDb / full);
            g.Target = g.Ours * g.DistW;
            g.Gain = Mathf.Pow(10f, -Plugin.FarGunsExtraDb.Value * g.Target / 20f);
            return g;
        }

        private static void SetGain(AudioSourceContainer c, float gain)
        {
            if (c._sources == null) return;
            float now = Time.time;
            for (int i = 0; i < c._sources.Count; i++)
            {
                BetterSource b = c._sources[i];
                if (b == null) continue;
                if (!Vols.TryGetValue(b, out V v))
                {
                    if (gain >= 0.999f) continue;
                    v = new V { Raw = b.OcclusionVolumeFactor };
                    Vols[b] = v;
                }
                v.Gain = gain; v.Seen = now;
            }
        }

        private static void VolumePrefix(BetterSource __instance)
        {
            if (Vols.Count == 0 || !Vols.TryGetValue(__instance, out V v)) return;
            float cur = __instance.OcclusionVolumeFactor;
            if (Mathf.Abs(cur - v.WrittenF) > 1e-5f) v.Raw = cur; // the game set a new factor
            v.WrittenF = Mathf.Clamp01(v.Raw * v.Gain);
            __instance.OcclusionVolumeFactor = v.WrittenF;
        }

        private static void Release(BetterSource b, V v)
        {
            if (b == null) return;
            if (Mathf.Abs(b.OcclusionVolumeFactor - v.WrittenF) < 1e-5f) b.OcclusionVolumeFactor = v.Raw;
        }

        // Once a second: let go of sources and containers not updated for 2 s (sound ended, bot gone, setting off).
        private static void Sweep()
        {
            float now = Time.time;
            if (now < _nextSweep) return;
            _nextSweep = now + 1f;
            GoneV.Clear();
            foreach (KeyValuePair<BetterSource, V> kv in Vols)
                if (kv.Key == null || now - kv.Value.Seen > 2f || kv.Value.Gain >= 0.999f) { Release(kv.Key, kv.Value); GoneV.Add(kv.Key); }
            foreach (BetterSource b in GoneV) Vols.Remove(b);
            GoneG.Clear();
            foreach (KeyValuePair<AudioSourceContainer, G> kv in Gs) if (kv.Key == null || now - kv.Value.Seen > 2f) GoneG.Add(kv.Key);
            foreach (AudioSourceContainer c in GoneG) Gs.Remove(c);
        }

        private static void Row(AudioSourceContainer c, G g, float game, float applied)
        {
            if (!DiagLog.IsOpen || Time.time < g.NextRow || g.DistW <= 0f) return;
            g.NextRow = Time.time + 0.25f;
            var sb = DiagLog.Begin();
            DiagLog.AppendF(sb, Time.time - DiagRunner.RaidStartTime, 2); sb.Append(',');
            DiagLog.AppendI(sb, c.ID); sb.Append(',');
            DiagLog.AppendF(sb, g.Dist, 1); sb.Append(',');
            DiagLog.AppendF(sb, g.Enc, 2); sb.Append(',');
            DiagLog.AppendF(sb, g.T, 3); sb.Append(',');
            DiagLog.AppendF(sb, g.Thin, 2); sb.Append(',');
            DiagLog.AppendF(sb, g.BarrierF, 2); sb.Append(','); // held and faded: 0 clear .. 1 a building in the way
            DiagLog.AppendF(sb, g.LossDb, 1); sb.Append(',');
            DiagLog.AppendF(sb, g.Ours, 2); sb.Append(',');
            DiagLog.AppendF(sb, g.DistW, 2); sb.Append(',');
            DiagLog.AppendF(sb, g.Target, 3); sb.Append(',');
            DiagLog.AppendF(sb, game, 3); sb.Append(',');
            DiagLog.AppendF(sb, applied, 3); sb.Append(',');
            DiagLog.AppendF(sb, 20f * Mathf.Log10(Mathf.Max(g.Gain, 1e-4f)), 1); sb.Append(',');
            DiagLog.AppendB(sb, g.ShooterIn); sb.Append(',');
            if (g.ShooterIn) { DiagLog.AppendI(sb, g.Rooms); sb.Append(','); DiagLog.AppendF(sb, g.SClosure, 2); sb.Append(','); DiagLog.AppendF(sb, g.ShooterDb, 1); }
            else sb.Append(",,");
            DiagLog.EndRow("farguns.csv");
        }

        public static string Summary()
        {
            if (!Plugin.FarGunsInsideOn.Value && RaisedFrames == 0) return "FAR GUNS INSIDE (0.9.4): off\n";
            string avg = RaisedFrames > 0
                ? $"game's score {GameSum / RaisedFrames:0.00} raised to {AppliedSum / RaisedFrames:0.00} on average, {GainDbSum / RaisedFrames:0.0} dB extra"
                : "never raised";
            return $"FAR GUNS INSIDE (0.9.4 {(Plugin.FarGunsInsideOn.Value ? "ON" : "off")}, full at {Plugin.FarGunsFullDb.Value:0} dB, extra up to {Plugin.FarGunsExtraDb.Value:0} dB, thin walls {Plugin.FarGunsThinWalls.Value:0.00}, building in the way {Plugin.FarGunsBarrierDb.Value:0} dB, blend {Plugin.FarGunsBlendFromM.Value:0}-{Plugin.FarGunsBlendToM.Value:0} m): " +
                   $"raised for {RaisedFrames} updates ({avg}); outside-the-opening tests {BarrierTests}, hit something {Barriers} (each hit held {HoldS:0} s, faded over {FadeS:0} s); " +
                   $"shooter in another building {OtherBuildingFrames} updates ({(OtherBuildingFrames > 0 ? ShooterDbSum / OtherBuildingFrames : 0):0.0} dB on their side on average), in your building left to the game {SameBuildingFrames}, no route yet {NoRouteFrames}  (farguns.csv)\n" + SummaryOutdoors();
        }
    }
}
