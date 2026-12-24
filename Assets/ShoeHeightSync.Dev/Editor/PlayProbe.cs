#if SHOE_AV3EMULATOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Lyuma.Av3Emulator.Runtime;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace ShoeHeightSync.Dev
{
    /// <summary>
    /// Changes outfits in Play mode with the Av3 Emulator and writes down what happened. This is the only check that runs the parameter drivers,
    /// tracking controls and pose space together, so run it after every change to Raise.cs.
    /// It cannot replace VRChat itself: the emulator has no IK. It also puts the viewpoint at the head of the animation wherever the headset is, while VRChat
    /// seems to take the headset for that head, see docs/decisions.md. So the check keeps a second account of where the viewpoint would be then, and both have to be right.
    /// </summary>
    public static class PlayProbe
    {
        public const string Result = "Library/ShoeHeightSync/probe.txt";
        const float Settle = 2;
        const float Fall = 100;   // mm. More than that is the body falling to the floor.
        const float Dip = 1;      // mm. How far the body may leave the straight way from its old to its new height.
        const float Turn = 0.5f;  // degrees. Changing shoes must not change the pose.
        /// <summary>Where the viewpoint has to be at the end of a step: at the height of the shoe worn, at that of the main shoe, where it was before, higher together with the body by what the tallest shoe is over the main one, or not judged.</summary>
        enum Eye { Shoe, Main, Same, Up, Any }

        /// <summary>A pose tool on the avatar, by its parameters.</summary>
        public sealed class Tool
        {
            /// <summary>Plays a sitting pose at the value <see cref="sitting"/>, 0 is off.</summary>
            public string pose; public int sitting = 1;
            /// <summary>The height slider of the pose.</summary>
            public string height;
            /// <summary>Holds the hips while standing. Null if the tool cannot do that.</summary>
            public string hold;
            /// <summary>Takes the viewpoint and leaves the hips alone. Null if the tool cannot do that.</summary>
            public string grab;
        }

        [MenuItem("Tools/鞋底高度同步 开发/运行模式：逐套换装并记录（桌面）")] static void Desktop() => RunOnMannequin(false);
        [MenuItem("Tools/鞋底高度同步 开发/运行模式：逐套换装并记录（VR 半身）")] static void HalfBody() => RunOnMannequin(true);
        public static void RunOnMannequin(bool vr, bool storm = false) => Run(Mannequin.Name, Mannequin.Outfit, vr, new Tool { pose = Mannequin.Pose, height = Mannequin.PoseHeight, hold = Mannequin.Hold, grab = Mannequin.Grab }, storm, Mannequin.Outfits.Select(o => (o.value, o.shoe ?? o.outfit, (float?)(o.mm - Mannequin.Outfits[0].mm))).ToArray());

        [MenuItem("Tools/鞋底高度同步 开发/运行模式：逐套换装并记录（桌面）", true), MenuItem("Tools/鞋底高度同步 开发/运行模式：逐套换装并记录（VR 半身）", true)]
        static bool CanRun() => EditorApplication.isPlaying;

        /// <param name="avatar">Name of the avatar object in the scene.</param>
        /// <param name="parameter">The Int or Bool parameter that changes outfits.</param>
        /// <param name="vr">True starts in VR with headset and controllers, false on the desktop. Pose tools behave differently in the two.</param>
        /// <param name="tool">A pose tool on the avatar. Null skips the steps with it.</param>
        /// <param name="storm">Instead of the steps, do random things in quick succession, and look whether all is well once it is quiet.</param>
        /// <param name="outfits">Value, label, and the expected height over the main shoe in millimetres (null = do not judge). The first one must be the main shoe.</param>
        public static void Run(string avatar, string parameter, bool vr, params (int value, string label, float? mm)[] outfits) => Run(avatar, parameter, vr, null, false, outfits);
        public static void Run(string avatar, string parameter, bool vr, Tool tool, bool storm, params (int value, string label, float? mm)[] outfits)
        {
            if (!EditorApplication.isPlaying) throw new InvalidOperationException("先进入 Play。");
            Application.runInBackground = true;
            Directory.CreateDirectory(Path.GetDirectoryName(Result));
            File.WriteAllText(Result, "");

            LyumaAv3Runtime me = UnityEngine.Object.FindObjectsOfType<LyumaAv3Runtime>().First(r => r.name == avatar);
            LyumaAv3Runtime Mirror() => UnityEngine.Object.FindObjectsOfType<LyumaAv3Runtime>().FirstOrDefault(r => r.name.StartsWith(avatar) && r.name.Contains("Mirror"));
            if (vr) { me.VRMode = true; me.TrackingType = LyumaAv3Runtime.TrackingTypeIndex.HeadHands; }
            bool wobble = false, deep = false; float nod = 0;
            void Set(string name, float value)
            {
                if (me.IntToIndex.TryGetValue(name, out int i)) me.Ints[i].value = (int)value;
                else if (me.FloatToIndex.TryGetValue(name, out i)) { me.Floats[i].value = value; me.Floats[i].expressionValue = value; }
                else if (me.BoolToIndex.TryGetValue(name, out i)) me.Bools[i].value = value != 0;
                else throw new ArgumentException($"模型没有参数 {name}");
            }
            bool Is(string name) => me.BoolToIndex.TryGetValue(name, out int b) ? me.Bools[b].value : me.FloatToIndex.TryGetValue(name, out b) && me.Floats[b].value > 0.5f;
            // The mirror copy has no humanoid avatar in the emulator, so go by the path of the bone.
            var bone = me.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Hips);
            string path = AnimationUtility.CalculateTransformPath(bone, me.transform);
            float Hips(LyumaAv3Runtime r) => r && r.transform.Find(path) ? (r.transform.Find(path).position.y - r.transform.position.y) * 1000 : float.NaN;
            float uploaded = me.GetComponent<VRCAvatarDescriptor>().ViewPosition.y;
            float View() => (me.IKTrackingOutputData.ViewPosition.y - uploaded) * 1000;
            // Where the viewpoint would be if entering pose space took the headset, wherever it is, for the head of the pose. Every call overwrites the mark.
            float shift = 0; const float Mark = 77;
            void Follow()
            {
                var v = me.IKTrackingOutputData.ViewPosition;
                if (v.z == Mark) return;
                shift = v == me.GetComponent<VRCAvatarDescriptor>().ViewPosition ? 0 : (v.y - me.Upright * uploaded) * 1000;
                v.z = Mark; me.IKTrackingOutputData.ViewPosition = v;
            }
            bool HipsHeld() => me.IKTrackingOutputData.trackingHip == VRC.SDKBase.VRC_AnimatorTrackingControl.TrackingType.Animation;
            var animator = me.GetComponent<Animator>();
            var limbs = new[] { HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Neck, HumanBodyBones.Head, HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot }
                .Select(animator.GetBoneTransform).Where(t => t).ToArray();
            // How much lower the head is in the idle animation than in the rest pose the view ball was placed in, measured with the main shoe on.
            float Idle = 0;
            float Eyes() { var d = me.IKTrackingOutputData; var h = animator.GetBoneTransform(HumanBodyBones.Head); return me.transform.InverseTransformPoint(h.TransformPoint(d.HeadRelativeViewPosition)).y; }
            Quaternion[] Pose() => limbs.Select(t => t.localRotation).ToArray();

            // still: only the shoes change, so nothing but the height may move. moves: how often the viewpoint may go to another height.
            // hips: whether a tool holds them at the end. half: done once, as soon as the viewpoint is half way.
            var steps = new List<(string label, float? mm, bool standing, bool still, int moves, Eye eye, bool? hips, Action half, float seconds, Action act)>();
            void Step(string label, float? mm, bool standing, Action act, bool still = false, int moves = int.MaxValue, Eye eye = Eye.Shoe, bool? hips = null, Action half = null, float seconds = Settle) =>
                steps.Add((label, mm, standing, still, moves, eye, hips ?? (standing ? false : (bool?)null), half, seconds, act));
            bool raging = false; var tracking = me.TrackingType;
            void Dance(bool on) { if (me.IntToIndex.ContainsKey("VRCEmote")) Set("VRCEmote", on ? 1 : 0); }
            void Calm()
            {
                raging = false;
                me.Upright = 1; me.Velocity = Vector3.zero; me.Seated = me.InStation = me.AFK = false; me.Grounded = true; Dance(false);
                me.TrackingType = tracking;
                Set(BuildPass.Param, 1);
                if (tool != null) foreach (var name in new[] { tool.pose, tool.height, tool.hold, tool.grab }) if (name != null) Set(name, 0);
            }
            if (storm)
            {
                Step(outfits[0].label, outfits[0].mm, true, () => Set(parameter, outfits[0].value));
                for (int i = 0; i < 8; i++)
                {
                    var o = outfits[1 + i % (outfits.Length - 1)];
                    Step("storm " + (i + 1), null, false, () => raging = true, eye: Eye.Any, seconds: 5);
                    Step(o.label, o.mm, false, () => { Calm(); Set(parameter, o.value); }, hips: false, seconds: 3.5f);
                }
            }
            else foreach (var o in outfits) Step(o.label, o.mm, true, () => Set(parameter, o.value), true);
            if (!storm && outfits.Any(o => o.mm > 0))
            {
                var t = outfits.OrderByDescending(o => o.mm ?? 0).First(); // the postures are tried in the tallest shoe
                Step(t.label + " again", t.mm, true, () => Set(parameter, t.value), true);
                if (vr)
                {
                    // Headset higher or lower than VRChat expects: SteamVR seated/standing, a playspace mover, leaning. The wearer still stands, so nothing may happen.
                    Step("headset lower", t.mm, true, () => me.Upright = 0.88f, true, 0);
                    Step("headset up and down", t.mm, true, () => wobble = true, true, 0);
                    // Leaning or bending the knees: the avatar's own pose tool may switch to a half crouch below 0.8, which is no reason to touch the viewpoint.
                    Step("bend and stretch", null, false, () => deep = true, false, 0);
                    Step("headset normal", t.mm, true, () => { wobble = deep = false; me.Upright = 1; }, false, 0);
                    // Moving the viewpoint now would take the lowered headset for the full height: whatever SteamVR, a playspace mover or the wearer did would be undone.
                    Step("other shoe, lower", outfits[0].mm, true, () => { me.Upright = 0.88f; Set(parameter, outfits[0].value); }, true);
                    Step("back, lower", t.mm, true, () => Set(parameter, t.value), true, eye: Eye.Main);
                    Step("headset normal 2", t.mm, true, () => me.Upright = 1);
                    // The nearer to upright, the less of that is undone. It must never be more than what the shoes are worth.
                    float share = (t.mm ?? 0) / 1000 / uploaded;
                    Step("almost, main shoe", outfits[0].mm, true, () => { me.Upright = 1 - share * 1.15f; Set(parameter, outfits[0].value); }, true);
                    Step("almost, back", t.mm, true, () => Set(parameter, t.value), true, eye: Eye.Main);
                    Step("nearly upright", t.mm, true, () => me.Upright = 1 - share * 0.7f, true);
                    Step("upright", t.mm, true, () => me.Upright = 1, true, 0);
                    // Bending while the viewpoint moves is worse than bending before, so it must stop, and rather go back than stay somewhere on the way.
                    Step("sink, main shoe", outfits[0].mm, true, () => Set(parameter, outfits[0].value), true);
                    Step("sink half way", t.mm, true, () => Set(parameter, t.value), true, eye: Eye.Main, half: () => me.Upright = 1 - share * 1.4f);
                    Step("upright 2", t.mm, true, () => me.Upright = 1, true);
                    // Nodding while standing, in and out of what is upright enough: no reason to try again with every nod.
                    Step("nod, main shoe", outfits[0].mm, true, () => Set(parameter, outfits[0].value), true);
                    Step("nodding", t.mm, true, () => { nod = share; Set(parameter, t.value); }, true, eye: Eye.Any, seconds: 3);
                    Step("nodding over", t.mm, true, () => { nod = 0; me.Upright = 1; }, true);
                    // From one shoe to another that is nearer to the main one: too low for the new shoe, but the viewpoint of the old one is far off.
                    var near = outfits.Where(o => o.mm != null && Mathf.Abs(o.mm.Value) > 1 && Mathf.Abs(o.mm.Value) + 1 < Mathf.Abs(o.mm.Value - t.mm.Value)).OrderBy(o => Mathf.Abs(o.mm.Value)).FirstOrDefault();
                    if (near.mm != null)
                    {
                        Step("low, nearer shoe", near.mm, true, () => { me.Upright = Mathf.Max(0.955f, 1 - Mathf.Abs(near.mm.Value) / 1000 / uploaded * 1.5f); Set(parameter, near.value); }, true, eye: Eye.Main);
                        Step("upright 3", near.mm, true, () => me.Upright = 1, true);
                        Step("walk, tall shoe", t.mm, true, () => Set(parameter, t.value), true);
                        Step("walk, nearer shoe", null, true, () => { me.Velocity = Vector3.forward * 2; Set(parameter, near.value); }, eye: Eye.Main);
                        Step("stop, tall shoe", t.mm, true, () => { me.Velocity = Vector3.zero; Set(parameter, t.value); });
                    }
                    Step("crouch, main shoe", null, false, () => { me.Upright = 0.5f; Set(parameter, outfits[0].value); }, eye: Eye.Main);
                    Step("crouch, back", null, false, () => Set(parameter, t.value), eye: Eye.Main);
                    Step("stand up again", t.mm, true, () => me.Upright = 1);
                }
                Step("walk, main shoe", null, true, () => { me.Velocity = Vector3.forward * 2; Set(parameter, outfits[0].value); }, eye: Eye.Main);
                Step("walk, back", null, true, () => Set(parameter, t.value));
                Step("stop", t.mm, true, () => me.Velocity = Vector3.zero);
                if (vr)
                {
                    Step("stop short, main", outfits[0].mm, true, () => Set(parameter, outfits[0].value));
                    Step("stop short, back", null, true, () => Set(parameter, t.value), eye: Eye.Any, half: () => me.Velocity = Vector3.forward * 2);
                    Step("stop again", t.mm, true, () => me.Velocity = Vector3.zero);
                }
                if (vr && tool?.hold != null)
                {
                    // Changing shoes must neither wait for the tool nor take the hips from it.
                    Step("hips held, main", null, true, () => { Set(tool.hold, 1); Set(parameter, outfits[0].value); }, eye: Eye.Main, hips: true);
                    Step("hips held, back", t.mm, true, () => Set(parameter, t.value), hips: true);
                    Step("hips let go", t.mm, true, () => Set(tool.hold, 0), false, 0);
                }
                if (vr && tool?.grab != null)
                {
                    Step("grabbed, main", outfits[0].mm, true, () => Set(parameter, outfits[0].value));
                    Step("grabbed half way", t.mm, true, () => Set(parameter, t.value), half: () => Set(tool.grab, 1));
                    Step("grab over", t.mm, true, () => Set(tool.grab, 0));
                }
                if (tool?.pose != null)
                {
                    string pose = tool.pose, lift = tool.height; int sitting = tool.sitting;
                    // The headset stays up while the tool plays a sitting pose, and the desktop does not crouch. Its viewpoint is not ours, and the head of the pose is not where the wearer is.
                    Step("pose", null, false, () => Set(pose, sitting), false, 0, Eye.Same);
                    Step("pose, main shoe", null, false, () => Set(parameter, outfits[0].value), eye: Eye.Main);
                    Step("pose, back", null, false, () => Set(parameter, t.value), eye: Eye.Main);
                    Step("pose off", t.mm, true, () => Set(pose, 0));
                    // With its height slider up the tool has moved the viewpoint to the pose: other shoes move both together.
                    Step("pose lifted", null, false, () => { Set(lift, 0.5f); Set(pose, sitting); }, eye: Eye.Any);
                    Step("lifted, main shoe", null, false, () => Set(parameter, outfits[0].value), eye: Eye.Any);
                    Step("lifted, back", null, false, () => Set(parameter, t.value), eye: Eye.Up);
                    Step("pose off again", t.mm, false, () => { Set(pose, 0); Set(lift, 0); });
                }
                int stanceMoves = vr ? 0 : 2;
                // VR keeps its view. Desktop can release and resample once per transition.
                Step("crouch", null, false, () => me.Upright = 0.5f, false, stanceMoves);
                Step("stand up", t.mm, true, () => me.Upright = 1, false, stanceMoves);
                Step("prone", null, false, () => me.Upright = 0.3f, false, stanceMoves);
                Step("get up", t.mm, true, () => me.Upright = 1, false, stanceMoves);
                Step("sit", null, false, () => me.Seated = true);
                Step("leave seat", t.mm, true, () => me.Seated = false);
                Step("full-body", null, true, eye: Eye.Main, act: () => { me.VRMode = true; me.TrackingType = LyumaAv3Runtime.TrackingTypeIndex.HeadHandsHipFeet; });
                Step("half-body", t.mm, true, () => me.TrackingType = LyumaAv3Runtime.TrackingTypeIndex.HeadHands);
                Step("switch off", 0, true, () => Set(BuildPass.Param, 0), true);
                Step("switch on", t.mm, true, () => Set(BuildPass.Param, 1), true);
            }

            var log = new StringBuilder("step                 level  hips mm  mirror  lowest   view mm  headset  moves   sets    dip   turn  verdict\n");
            // Reproducible, and different things at the same time.
            var dice = new System.Random(20261225); float nextThing = 0;
            void Rage()
            {
                if (Time.time < nextThing) return;
                nextThing = Time.time + 0.03f + 0.4f * (float)dice.NextDouble();
                bool Coin() => dice.Next(2) == 0;
                switch (dice.Next(tool == null ? 9 : 13))
                {
                    case 0: case 1: case 2: Set(parameter, outfits[dice.Next(outfits.Length)].value); break;
                    case 3: me.Upright = new[] { 1, 1, 0.97f, 0.9f, 0.5f, 0.3f }[dice.Next(6)]; break;
                    case 4: me.Velocity = Coin() ? Vector3.zero : Vector3.forward * 2; break;
                    case 5: me.Seated = me.InStation = Coin(); break;
                    case 6: Set(BuildPass.Param, Coin() ? 1 : 0); break;
                    case 7: if (vr) me.TrackingType = Coin() ? LyumaAv3Runtime.TrackingTypeIndex.HeadHands : LyumaAv3Runtime.TrackingTypeIndex.HeadHandsHipFeet; else me.Grounded = Coin(); break;
                    case 8: if (Coin()) me.AFK = !me.AFK; else Dance(Coin()); break;
                    case 9: Set(tool.pose, Coin() ? 0 : tool.sitting); break;
                    case 10: Set(tool.height, Coin() ? 0 : 0.5f); break;
                    case 11: if (tool.hold != null) Set(tool.hold, Coin() ? 1 : 0); break;
                    case 12: if (tool.grab != null) Set(tool.grab, Coin() ? 1 : 0); break;
                }
            }
            // What our parameters did during the step. Written out when it fails.
            float since = Time.time; var history = new List<string>(); var known = new Dictionary<string, string>();
            void Remember()
            {
                void Note(string name, string value) { if (!known.TryGetValue(name, out var old) || old != value) { known[name] = value; history.Add($"{Time.time - since:0.00} {name}={value}"); } }
                foreach (var p in me.IntToIndex) if (p.Key.StartsWith(BuildPass.Param) && !p.Key.EndsWith("/Count")) Note(p.Key.Substring(BuildPass.Param.Length), me.Ints[p.Value].value.ToString());
                foreach (var p in me.BoolToIndex) if (p.Key.StartsWith(BuildPass.Param)) Note(p.Key.Substring(BuildPass.Param.Length), me.Bools[p.Value].value ? "1" : "0");
                foreach (var name in new[] { "/Still", "/Calm" }) Note(name, Is(BuildPass.Param + name) ? "1" : "0");
                Note("Upright", me.Upright.ToString("0.00")); Note("Moving", me.Velocity == Vector3.zero ? "0" : "1"); Note("View", View().ToString("0"));
            }
            int at = -1, frame = -1, failed = 0, moves = 0, sets = 0; float zero = 0, lowest = 0, start = 0, low = 0, high = 0, seen = 0, turn = 0, travel = 0, last = 0; bool up = true, following = false, others = false, halfDone = false, taken = false; int grabs = 0;
            var was = Pose(); float eyeStart = 0;
            void Tick()
            {
                if (!EditorApplication.isPlaying || !me) { EditorApplication.update -= Tick; return; }
                EditorApplication.QueuePlayerLoopUpdate();
                if (Time.frameCount == frame) return;
                frame = Time.frameCount;
                Follow();
                float now = Hips(me) - zero;
                travel += Mathf.Abs(now - last); last = now;
                if (at >= 0 && !halfDone && steps[at].half != null && me.IntToIndex.TryGetValue(BuildPass.Param + "/Count", out int count) && Is(BuildPass.Param + "/ViewOwned") && me.Ints[count].value is > 3 and < 9) { halfDone = true; steps[at].half(); }
                if (raging) Rage();
                if (!wobble && nod == 0) Remember();
                if (up |= now > -Fall) lowest = Mathf.Min(lowest, now); // after crouching or sitting, wait until the body has come up once
                low = Mathf.Min(low, now); high = Mathf.Max(high, now);
                if (Mathf.Abs(View() - seen) > 0.2f) { seen = View(); moves++; }
                if (Is(BuildPass.Param + "/ViewOwned") != following && (following = !following)) sets++;
                others |= Is(Raise.Busy); // another tool on the avatar moved the viewpoint
                for (int i = 0; i < limbs.Length; i++) turn = Mathf.Max(turn, Quaternion.Angle(was[i], limbs[i].localRotation));
                if (HipsHeld() != taken && (taken = !taken)) grabs++;
                if (nod > 0) me.Upright = 1 - nod * (1.05f + 0.35f * Mathf.Sin(Time.time * 25)); // four times a second
                if (wobble) me.Upright = (deep ? 0.82f : 0.9f) + (deep ? 0.12f : 0.06f) * Mathf.Sin(Time.time * 6);
                if (Time.time - since < (at < 0 ? Settle : steps[at].seconds)) return;
                if (at >= 0)
                {
                    var (label, mm, standing, still, allowed, eye, hips, half, _, _) = steps[at];
                    if (at == 0) { zero = Hips(me); lowest = 0; start = low = high = 0; turn = 0; Idle = (Eyes() - uploaded) * 1000; log.AppendLine($"(idle animation: eyes {Idle:+0.0;-0.0;0} mm from the view ball)"); }
                    float rise = Hips(me) - zero, view = View(), mirror = Hips(Mirror()) - zero;
                    bool fell = standing && lowest < -Fall;
                    // Further down or up than both the old and the new height: the body bounced on the way.
                    float dip = Mathf.Max((travel - Mathf.Abs(rise - start)) / 2, Mathf.Min(start, rise) - low, high - Mathf.Max(start, rise));
                    var wrong = new List<string>();
                    if (fell) wrong.Add("FELL");
                    if (mm != null && Mathf.Abs(rise - mm.Value) >= 1) wrong.Add($"EXPECTED {mm}");
                    if (eye != Eye.Up && mm == null && Is(Raise.Busy)) eye = Eye.Any; // the tool has it, so it is where the tool wants it
                    if (mm != null && Is(Raise.Busy) != (tool?.grab != null && Is(tool.grab))) wrong.Add("WRONG ABOUT THE TOOL");
                    // The viewpoint of other shoes goes by the head of the pose being played, the uploaded one by the rest pose.
                    float? eyes = eye == Eye.Main ? 0 : eye == Eye.Same ? eyeStart : eye == Eye.Up ? eyeStart + rise - start : eye == Eye.Shoe && mm != null ? mm + (Mathf.Abs(mm.Value) < 0.5f ? 0 : Idle) : null;
                    if (eyes != null && Mathf.Abs(view - eyes.Value) >= 2) wrong.Add($"VIEW NOT {eyes:0.0}");
                    // Body and viewpoint together, by what the shoes differ. A pose that leans turns a little of that sideways.
                    if (eye == Eye.Up && outfits.Max(o => o.mm) is float tallest && Mathf.Abs(rise - start - tallest) >= Mathf.Max(1, 0.05f * tallest)) wrong.Add($"BODY NOT {tallest:0.0} HIGHER");
                    // While upright again the headset may be off by no more than the shoes are worth, or it would have been better to leave it alone.
                    float? off = vr && mm != null && eye == Eye.Shoe && me.Upright >= 1 ? shift - eyes : null;
                    if (off != null && Mathf.Abs(off.Value) >= Mathf.Max(2, Mathf.Abs(mm.Value))) wrong.Add("HEADSET");
                    if (vr && hips != null && HipsHeld() != hips) wrong.Add(hips.Value ? "HIPS TAKEN AWAY" : "HIPS NOT GIVEN BACK");
                    if (half != null && !halfDone) wrong.Add("NEVER HALF WAY");
                    if (vr && standing && grabs > 2) wrong.Add($"HIPS TAKEN {grabs} TIMES");
                    if (label == "full-body" && me.Ints[me.IntToIndex[Raise.Level]].value != 0) wrong.Add("LIFTED");
                    if (label == "full-body" && Mathf.Abs(rise - zero * (Footwear.Factor(uploaded, outfits.Max(o => o.mm).Value / 1000) - 1)) >= 2) wrong.Add("SIZE");
                    if (float.IsNaN(mirror)) wrong.Add("NO MIRROR");
                    if (mm != null && Mathf.Abs(mirror - rise) >= 1) wrong.Add("MIRROR");
                    if (still && dip > Dip) wrong.Add("BOUNCED");
                    if (still && turn > Turn) wrong.Add("POSE CHANGED");
                    if (sets > allowed && !others) wrong.Add("VIEW SET AGAIN");
                    if (moves > allowed && !others) wrong.Add("VIEW MOVED");
                    if (wrong.Count > 0) { failed++; log.AppendLine("   " + string.Join("  ", history.Skip(Mathf.Max(0, history.Count - 60)))); }
                    log.AppendLine($"{label,-20} {me.Ints[me.IntToIndex[Raise.Level]].value,5} {rise,8:+0.0;-0.0;0} {mirror,7:+0.0;-0.0;0} {lowest,7:0} {view,9:+0.0;-0.0;0} {(off == null ? "" : off.Value.ToString("+0.0;-0.0;0")),8} {moves,6} {sets,6} {(still ? dip : 0),6:0.0} {(still ? turn : 0),6:0.0}  {(wrong.Count > 0 ? string.Join(", ", wrong) : mm == null ? "-" : "ok")}{(others ? "  (another tool used the viewpoint)" : "")}");
                }
                if (++at >= steps.Count)
                {
                    EditorApplication.update -= Tick;
                    log.AppendLine(failed == 0 ? "PASS" : $"FAIL {failed}");
                    File.WriteAllText(Result, log.ToString());
                    if (failed == 0) Debug.Log("[ShoeHeightSync probe]\n" + log); else Debug.LogError("[ShoeHeightSync probe]\n" + log);
                    return;
                }
                now = Hips(me) - zero;
                start = low = high = now; seen = View(); moves = sets = 0; turn = travel = 0; last = now; halfDone = false; grabs = 0; history.Clear();
                others &= at > 0 && steps[at - 1].mm == null; // a tool that moved the viewpoint while down: it has to be set again once up
                was = Pose(); eyeStart = seen;
                steps[at].act(); since = Time.time; up = at == 0 || now > -Fall; lowest = at > 0 && up ? now : 0;
            }
            EditorApplication.update += Tick;
        }
    }
}
#endif
