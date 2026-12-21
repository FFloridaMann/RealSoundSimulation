using System;
using System.Text;
using Audio.SpatialSystem;
using Audio.SpatialSystem.SpatialAudioCalculator.CombinedOcclusionCalculator;
using RealSoundSimulation.Acoustics;
using RealSoundSimulation.Diagnostics;
using HarmonyLib;
using UnityEngine;

namespace RealSoundSimulation.Fixes
{
    // 0.9.4 step 3 "Far guns outdoors" (user, 17 Nov 2026, Customs raid_20261117_114200 marks 1-2: on a doorway outside, a bot
    // 150-170 m out went 0.88 -> 0 -> 0.12 -> 0.15 -> 0 -> 0.66 between shots, flipping between the muffled and the normal gun
    // channel). Both outdoors the game only has its obstruction checks, and it runs some of them each update: straight line
    // alone averaged 0.65 for far bots, straight line + around 0.21, all three 0.49, none 0; fix 2 then says clear if any path
    // got through. Its rays also stop at 250 m.
    //
    // For bots both outdoors with you, from "blend from" on, this measures the detour itself, every 0.3 s per bot:
    //   straight line you -> shooter (the game's occlusion layers, to 500 m). Something blocks it:
    //     thin    narrower than about 3 m (a tree trunk, a post; Woods raid 13 Nov: open forest blocked the game's line 45% of
    //             the time): passed, costing "each tree or post dB" (up to 12 counted); the detour legs pass them too
    //     solid   the line is raised over it in steps (1-50 m) and moved left and right (2-40 m) until both legs are clear;
    //             the shortest detour delta (detour minus straight line) sets the loss by the standard barrier rule
    //             (Maekawa, 500 Hz): 10 log10(3 + 40 delta / wavelength) dB, at most "most dB a building or hill takes off";
    //             faded in over the first 0.2 m of detour so a line grazing an edge doesn't jump 0 <-> 5 dB;
    //             no clear way at all = that most.
    //   score  = loss / "full muffling at dB", gliding over 0.5 s so it never jumps between shots, and it REPLACES the game's
    //            flickering obstruction score (blended with the game's from "blend from" to "blend to").
    //   volume = up to "extra quieter dB" at full score, the same way as inside (the game's own loss tops out near 4 dB).
    // Log: outdoors.csv. Trees as a whole (3c) and air dulling with distance (3b) are later steps.
    internal static partial class FarGunsInside
    {
        public const string OutdoorsHeader = "t,container,dist,direct,thinPassed,via,detourM,lossDb,target,smoothed,distW,game,applied,gainDb";

        private static readonly float[] Ups = { 1f, 3f, 6f, 12f, 25f, 50f };
        private static readonly float[] Sides = { 2f, 5f, 10f, 20f, 40f };
        private static readonly string[] ViaNames = { "clear", "over", "left", "right", "none" };
        private const float MeasureS = 0.3f, GlideS = 0.5f, ThinHalfM = 1.5f, ThinDepthM = 1.5f, Wavelength = 343f / 500f, MaxRangeM = 1000f, GrazeM = 0.2f, DropHoldDb = 6f;
        private const int MaxThinCounted = 12, MaxSkips = 20, RayBudget = 250, RefineSteps = 5;
        private static int _rayBudget;

        public static int LooseOut, LooseIn, BudgetOut, DropsHeld, DropsConfirmed;

        private static SpatialAudioOcclusionCombinedCalculator _armed;
        private static AudioSourceContainer _armedC; private static G _armedG;
        private static float _armedGame, _armedApplied; private static bool _armedSeen;

        public static long OutFrames, OutReplaced; public static int OutTests, OutBlocked, OutThin, OutNoWay;
        public static double OutGameSum, OutAppliedSum, OutLossSum; private static readonly int[] ViaCount = new int[5];

        private static bool OnOut => Plugin.FarGunsOutdoorsOn.Value;

        private static void ApplyOutdoors(Harmony h)
        {
            // after fix 2's postfix (default priority), so ours is the last word for the bots we handle
            h.Patch(AccessTools.Method(typeof(SpatialAudioOcclusionCombinedCalculator), nameof(SpatialAudioOcclusionCombinedCalculator.GetScore)),
                postfix: new HarmonyMethod(typeof(FarGunsInside), nameof(ScorePostfix)) { priority = Priority.Last });
        }

        private static void ResetOutdoors()
        {
            Disarm();
            OutFrames = OutReplaced = 0; OutTests = OutBlocked = OutThin = OutNoWay = 0;
            OutGameSum = OutAppliedSum = OutLossSum = 0; Array.Clear(ViaCount, 0, ViaCount.Length);
            LooseOut = LooseIn = BudgetOut = DropsHeld = DropsConfirmed = 0;
        }

        // Loose far shots (user, 17 Nov 2026, Woods raid_20261117_131049 marks 1-2: shots 300-600 m played at full, unmuffled).
        // A bot past its container's idle range (~90 m) whose shot doesn't raise that range still has the game call this update
        // once as the sound starts (SoundOcclusionProcessor.OnSourcePlayed), but OnUpdateOcclusionEffects returns at
        // IsOutOfHearingRangeWithOffset before any muffling, so the sound plays as in open air from 600 m. Here our own result
        // is put through the game's own pipeline for that container instead: CalculateFinalOcclusionParams + ApplyOcclusionToSource
        // with our propagation (you inside) or obstruction (both outdoors) effect, then the occluder's effects are put back.
        private static void ApplyLoose(CombinedSpatialAudioOccluder occ, AudioSourceContainer c, G g)
        {
            if (g == null || occ == null || c == null) return;
            try
            {
                if (!c.IsValid || !c.IsOutOfHearingRangeWithOffset(5f)) return;   // in range: the game did its own pass
                float prop = 0f, obst = 0f;
                if (g.Outdoor) obst = Mathf.Clamp01(g.OSmooth * g.DistW);
                else if (g.Target > 0f) prop = Mathf.Clamp01(g.Target);
                else return;
                float p0 = occ.PropagationEffect, o0 = occ.ObstructionEffect;
                occ.PropagationEffect = prop; occ.ObstructionEffect = obst;
                try
                {
                    for (int i = 0; i < c.Count; i++)
                    {
                        BetterSource s = c[i];
                        if (s == null) continue;
                        occ.CalculateFinalOcclusionParams(c.CurrentAudioRoom, s, c.CurrentPosition);
                        occ.ApplyOcclusionToSource(s, true);
                    }
                }
                finally { occ.PropagationEffect = p0; occ.ObstructionEffect = o0; }
                if (g.Outdoor) { LooseOut++; g.ONextRow = 0f; OutRow(c, g, float.NaN, obst); }
                else { LooseIn++; g.NextRow = 0f; Row(c, g, float.NaN, prop); }
            }
            catch (Exception e) { DiagRunner.ReportOnce("far guns loose shots", e); }
        }

        private static void Disarm() { _armed = null; _armedC = null; _armedG = null; _armedSeen = false; }

        private static void Arm(CombinedSpatialAudioOccluder occ, AudioSourceContainer c, G g)
        {
            if (!(occ._obstructionCalculator is SpatialAudioOcclusionCombinedCalculator oc)) return;
            _armed = oc; _armedC = c; _armedG = g; _armedSeen = false;
        }

        private static void ScorePostfix(SpatialAudioOcclusionCombinedCalculator __instance, ref float __result)
        {
            if (_armed == null || !ReferenceEquals(__instance, _armed)) return;
            try
            {
                G g = _armedG;
                float game = Mathf.Clamp01(__result);
                __result = Mathf.Lerp(game, g.OSmooth, g.DistW);
                _armedGame = game; _armedApplied = __result; _armedSeen = true;
            }
            catch (Exception e) { DiagRunner.ReportOnce("far guns outdoors", e); }
        }

        private static void OutdoorsPostfix()
        {
            if (_armedG == null) return;
            try
            {
                if (_armedSeen)
                {
                    OutFrames++; OutGameSum += _armedGame; OutAppliedSum += _armedApplied;
                    if (Mathf.Abs(_armedApplied - _armedGame) > 0.05f) OutReplaced++;
                    OutRow(_armedC, _armedG, _armedGame, _armedApplied);
                }
            }
            catch (Exception e) { DiagRunner.ReportOnce("far guns outdoors", e); }
            Disarm();
        }

        private static G StepOutdoors(SpatialAudioSystem sas, AudioSourceContainer c, G g, Transform lt, ISpatialAudioRoom sr, float now)
        {
            // a far bot out of the game's range may have no current room (raid_20261117_131049 marks 1-2): count it as outdoors
            if (sr != null && sr.IsValid && !sas.IsSourceAndListenerInCommonOutdoor(sr)) { g.OHas = false; return g; }
            Vector3 a = lt.position, b = c.CurrentPosition;
            g.Dist = Vector3.Distance(a, b);
            float from = Plugin.FarGunsOutBlendFromM.Value;
            g.DistW = Mathf.InverseLerp(from, Mathf.Max(from + 1f, Plugin.FarGunsOutBlendToM.Value), g.Dist);
            if (g.DistW <= 0f) { g.OHas = false; return g; }

            if (!g.OHas || now >= g.ONext)
            {
                g.ONext = now + MeasureS;
                float before = g.OLossDb;
                Measure(sas, a, b, g);
                // one measurement that suddenly finds a much easier way (a small gap at ground level; Woods 17 Nov 178.7 s:
                // 20 dB -> 0.5 dB for one reading) is held until the next one agrees, 0.3 s later; rises are never held
                if (g.OHas && g.OLossDb < before - DropHoldDb && !g.ODropHeld) { g.ODropHeld = true; g.OLossDb = before; DropsHeld++; }
                else { if (g.ODropHeld && g.OLossDb < before - DropHoldDb) DropsConfirmed++; g.ODropHeld = false; }
            }
            float target = Mathf.Clamp01(g.OLossDb / Mathf.Max(1f, Plugin.FarGunsOutFullDb.Value));
            float dt = Mathf.Clamp(now - g.OLast, 0f, 0.5f); g.OLast = now;
            g.OSmooth = g.OHas ? Mathf.MoveTowards(g.OSmooth, target, dt / GlideS) : target;
            g.OHas = true;
            g.Outdoor = true;
            g.Target = target;
            g.Gain = Mathf.Pow(10f, -Plugin.FarGunsOutExtraDb.Value * g.OSmooth * g.DistW / 20f);
            return g;
        }

        private static void Measure(SpatialAudioSystem sas, Vector3 a, Vector3 b, G g)
        {
            int mask = sas.OcclusionSettings != null ? sas.OcclusionSettings.commonSettings.occlusionLayerMask.value : Physics.DefaultRaycastLayers;
            Vector3 ab = b - a;
            if (ab.magnitude < 1f) { g.OThin = 0; g.ODetour = 0f; g.OVia = 0; g.ODirect = true; g.OLossDb = 0f; return; }
            if (ab.magnitude > MaxRangeM) { b = a + ab.normalized * MaxRangeM; ab = b - a; }
            float len = ab.magnitude;
            Vector3 dir = ab / len;
            Vector3 side = Vector3.Cross(Vector3.up, dir);
            side = side.sqrMagnitude > 1e-4f ? side.normalized : Vector3.right;
            _rayBudget = RayBudget;
            OutTests++;

            // straight line, passing thin things (trunks, posts) on the way
            int thinN = 0;
            bool blocked = SolidBetween(a, b, mask, ref thinN, out RaycastHit hit);
            float thinDb = Mathf.Min(thinN, MaxThinCounted) * Plugin.FarGunsOutTreeDb.Value;
            if (!blocked)
            {
                if (_rayBudget < 0) { BudgetOut++; return; }   // ran out of rays: keep the last answer
                g.OThin = thinN; g.ODetour = 0f; g.OVia = 0; g.ODirect = true; g.OLossDb = thinDb;
                OutThin += thinN; ViaCount[0]++;
                return;
            }

            float maxDb = Plugin.FarGunsOutMaxDb.Value;
            Vector3 q0 = hit.point - dir * 0.5f;
            float best = float.MaxValue; int via = 4;
            for (int i = 0; i < Ups.Length; i++)
            {
                if (!ClearVia(a, q0 + Vector3.up * Ups[i], b, mask)) continue;
                float h = Refine(a, b, q0, Vector3.up, i > 0 ? Ups[i - 1] : 0f, Ups[i], mask);
                best = Detour(a, q0 + Vector3.up * h, b, len); via = 1; break;
            }
            for (int sgn = 1; sgn >= -1; sgn -= 2)
                for (int i = 0; i < Sides.Length; i++)
                {
                    Vector3 sd = side * sgn;
                    float lo = i > 0 ? Sides[i - 1] : 0f;
                    if (Detour(a, q0 + sd * lo, b, len) >= best) break;   // even the nearest point of this step is longer
                    if (!ClearVia(a, q0 + sd * Sides[i], b, mask)) continue;
                    float w = Refine(a, b, q0, sd, lo, Sides[i], mask);
                    float d = Detour(a, q0 + sd * w, b, len);
                    if (d < best) { best = d; via = sgn > 0 ? 2 : 3; }
                    break;
                }
            if (_rayBudget < 0) { BudgetOut++; return; }        // ran out of rays: keep the last answer

            g.ODirect = false; OutBlocked++; g.OThin = thinN; OutThin += thinN;
            g.OVia = via; ViaCount[via]++;
            if (via == 4) { OutNoWay++; g.ODetour = float.NaN; g.OLossDb = maxDb + thinDb; }
            else
            {
                g.ODetour = best;
                float n = 2f * Mathf.Max(0f, best) / Wavelength;
                // grazing an edge: the rule starts at ~5 dB for a detour of 0, but a line that just clears scores 0, so the
                // loss flicked 0 <-> 5 dB along an edge (Woods 17 Nov); fade it in over the first GrazeM of detour
                float graze = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(best / GrazeM));
                g.OLossDb = Mathf.Min(maxDb, 10f * Mathf.Log10(3f + 20f * n)) * graze + thinDb;
            }
            OutLossSum += g.OLossDb;
        }

        private static float Detour(Vector3 a, Vector3 q, Vector3 b, float len) => Vector3.Distance(a, q) + Vector3.Distance(q, b) - len;

        private static bool ClearVia(Vector3 a, Vector3 q, Vector3 b, int mask)
        {
            int dummy = 0;
            return !SolidBetween(a, q, mask, ref dummy, out _) && !SolidBetween(q, b, mask, ref dummy, out _);
        }

        // Woods raid 17 Nov marks 3-4: stepping slightly behind a rock next to you, the 1 m step over it gave a 0.33 m detour
        // (13.5 dB, nearly full muffling) where the true one was about 0.03 m (7 dB): close to you a coarse step is a steep
        // angle. Halve the gap between the last blocked and the first clear offset 5 times (1 m step -> 3 cm).
        private static float Refine(Vector3 a, Vector3 b, Vector3 q0, Vector3 dir, float lo, float hi, int mask)
        {
            for (int k = 0; k < RefineSteps && _rayBudget > 0; k++)
            {
                float mid = 0.5f * (lo + hi);
                if (ClearVia(a, q0 + dir * mid, b, mask)) hi = mid; else lo = mid;
            }
            return hi;
        }

        // Walks the line from -> to. Things narrower than about 3 m (a trunk, a post: two short rays 1.5 m to each side of the
        // hit, parallel to the line, both clear) are passed and counted; true = something solid (a wall, a rock face, a hill)
        // blocks it, with that hit. Woods raid 17 Nov: with a 2 m test from your own spot, the test rays themselves hit the next
        // trunk, so a bot 48 m into a forest came out as a 20 dB wall.
        private static bool SolidBetween(Vector3 from, Vector3 to, int mask, ref int thin, out RaycastHit solid)
        {
            solid = default;
            Vector3 v = to - from; float len = v.magnitude;
            if (len < 0.6f) return false;
            Vector3 dir = v / len;
            Vector3 side = Vector3.Cross(Vector3.up, dir);
            side = side.sqrMagnitude > 1e-4f ? side.normalized : Vector3.right;
            float gone = 0f;
            for (int k = 0; k < MaxSkips; k++)
            {
                float rest = len - gone - 0.5f;
                if (rest <= 0f) return false;
                if (_rayBudget <= 0) { _rayBudget = -1; return false; }   // out of rays: Measure keeps the last answer
                _rayBudget -= 3;
                if (!CountedRay.Raycast(from + dir * gone, dir, out RaycastHit hit, rest, mask, QueryTriggerInteraction.Ignore)) return false;
                solid = hit;
                Vector3 s0 = hit.point - dir * 1f;
                bool thinThing = !CountedRay.Raycast(s0 + side * ThinHalfM, dir, 3f, mask, QueryTriggerInteraction.Ignore)
                              && !CountedRay.Raycast(s0 - side * ThinHalfM, dir, 3f, mask, QueryTriggerInteraction.Ignore);
                if (!thinThing) return true;
                thin++;
                gone += hit.distance + ThinDepthM;
            }
            return true; // that many things in a row is a wall of them
        }

        private static void OutRow(AudioSourceContainer c, G g, float game, float applied)
        {
            if (!DiagLog.IsOpen || Time.time < g.ONextRow) return;
            g.ONextRow = Time.time + 0.25f;
            StringBuilder sb = DiagLog.Begin();
            DiagLog.AppendF(sb, Time.time - DiagRunner.RaidStartTime, 2); sb.Append(',');
            DiagLog.AppendI(sb, c.ID); sb.Append(',');
            DiagLog.AppendF(sb, g.Dist, 1); sb.Append(',');
            DiagLog.AppendB(sb, g.ODirect); sb.Append(',');
            DiagLog.AppendI(sb, g.OThin); sb.Append(',');
            sb.Append(ViaNames[g.OVia]); sb.Append(',');
            DiagLog.AppendF(sb, g.ODetour, 2); sb.Append(',');
            DiagLog.AppendF(sb, g.OLossDb, 1); sb.Append(',');
            DiagLog.AppendF(sb, g.Target, 3); sb.Append(',');
            DiagLog.AppendF(sb, g.OSmooth, 3); sb.Append(',');
            DiagLog.AppendF(sb, g.DistW, 2); sb.Append(',');
            DiagLog.AppendF(sb, game, 3); sb.Append(',');
            DiagLog.AppendF(sb, applied, 3); sb.Append(',');
            DiagLog.AppendF(sb, 20f * Mathf.Log10(Mathf.Max(g.Gain, 1e-4f)), 1);
            DiagLog.EndRow("outdoors.csv");
        }

        private static string SummaryOutdoors()
        {
            if (!Plugin.FarGunsOutdoorsOn.Value && OutFrames == 0) return "FAR GUNS OUTDOORS (0.9.4): off\n";
            string avg = OutFrames > 0 ? $"game's score {OutGameSum / OutFrames:0.00}, ours applied {OutAppliedSum / OutFrames:0.00} on average, changed by more than 0.05 in {100.0 * OutReplaced / OutFrames:0}%" : "never applied";
            return $"FAR GUNS OUTDOORS (0.9.4 {(Plugin.FarGunsOutdoorsOn.Value ? "ON" : "off")}, most {Plugin.FarGunsOutMaxDb.Value:0} dB, full at {Plugin.FarGunsOutFullDb.Value:0} dB, extra up to {Plugin.FarGunsOutExtraDb.Value:0} dB, trees and posts {Plugin.FarGunsOutTreeDb.Value:0.0} dB each, blend {Plugin.FarGunsOutBlendFromM.Value:0}-{Plugin.FarGunsOutBlendToM.Value:0} m): " +
                   $"{OutFrames} updates ({avg}); measures {OutTests}, line blocked {OutBlocked} (way found over {ViaCount[1]}, left {ViaCount[2]}, right {ViaCount[3]}, none {OutNoWay}; mean loss {(OutBlocked > 0 ? OutLossSum / OutBlocked : 0):0.0} dB), thin things passed {OutThin}, out of rays (kept last) {BudgetOut}, sudden drops held for one reading {DropsHeld} (next reading agreed {DropsConfirmed}); " +
                   $"loose far shots the game skipped, muffled by us: outdoors {LooseOut}, you inside {LooseIn}  (outdoors.csv)\n";
        }
    }
}
