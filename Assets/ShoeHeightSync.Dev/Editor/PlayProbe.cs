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
using Hold = VRC.SDKBase.VRC_AnimatorTrackingControl.TrackingType;
using Tracking = Lyuma.Av3Emulator.Runtime.LyumaAv3Runtime.TrackingTypeIndex;

namespace ShoeHeightSync.Dev
{
    /// <summary>
    /// Changes outfits in Play mode with the Av3 Emulator and writes down what happened. This is the only check that runs the parameter drivers,
    /// tracking controls and pose space together, so run it after every change to Raise.cs.
    /// Every step asks the same few things: is the body as high as the shoes are, is the viewpoint at the head one sees, are the hips free again, and was it done at once.
    /// It cannot replace VRChat itself: the emulator has no IK, and it puts the viewpoint at the head of the animation wherever the headset is, while VRChat
    /// seems to take the headset for that head, see docs/decisions.md. So in VR the check goes on from there itself and moves the viewpoint with the headset.
    /// Nobody knows for sure whether Upright then tells the height of the headset in the room or of the viewpoint in the avatar. So in VR everything is done twice, once for each.
    /// </summary>
    public static class PlayProbe
    {
        public const string Result = "Library/ShoeHeightSync/probe.txt";
        const float Dip = 1;      // mm. How far the body may leave the straight way from its old to its new height.
        const float Turn = 0.5f;  // degrees. Changing shoes must not change the pose.
        const float Risen = 15;   // mm. Somebody who has just got up may still be a little below their full height.
        const int Many = int.MaxValue;

        /// <summary>Where the viewpoint has to be: at the head one sees, where it was before, or not judged.</summary>
        enum Eye { Head, Stays, Any }

        /// <summary>A pose tool on the avatar, by its parameters. It may leave pose space whenever it likes.</summary>
        public sealed class Tool
        {
            /// <summary>Plays a sitting pose at the value <see cref="sitting"/>, 0 is off.</summary>
            public string pose; public int sitting = 1;
            /// <summary>The height slider of the pose.</summary>
            public string height;
            /// <summary>It already plays a pose of its own when the wearer only stoops, below 0.8.</summary>
            public bool stoops;
        }

        sealed class Step
        {
            public string label; public Action act; public float seconds;
            /// <summary>How high the body has to be over the main shoe at the end, and by how much it has to have risen. Millimetres.</summary>
            public float? mm, gains;
            public Eye eye; public float within;
            /// <summary>How often the viewpoint may be put to the head.</summary>
            public int loops;
            /// <summary>Nothing changes but the shoes, so the body may neither bounce nor change its pose.</summary>
            public bool still;
            /// <summary>Where the headset moves during the step, 1 = standing upright.</summary>
            public Func<float, float> headset;
            public Func<string> also;
        }

        [MenuItem("Tools/鞋底高度同步 开发/运行模式：逐套换装并记录（桌面）")] static void Desktop() => RunOnMannequin(false);
        [MenuItem("Tools/鞋底高度同步 开发/运行模式：逐套换装并记录（VR 半身）")] static void HalfBody() => RunOnMannequin(true);
        [MenuItem("Tools/鞋底高度同步 开发/运行模式：逐套换装并记录（桌面）", true), MenuItem("Tools/鞋底高度同步 开发/运行模式：逐套换装并记录（VR 半身）", true)]
        static bool CanRun() => EditorApplication.isPlaying;

        public static void RunOnMannequin(bool vr, int storm = 0, bool poseTool = true) => Run(Mannequin.Name, Mannequin.Outfit, vr,
            poseTool ? new Tool { pose = Mannequin.Pose, height = Mannequin.PoseHeight } : null, storm, Mannequin.Outfits.Select(o => (o.value, o.shoe ?? o.outfit, (float?)(o.mm - Mannequin.Outfits[0].mm))).ToArray());

        /// <param name="avatar">Name of the avatar object in the scene.</param>
        /// <param name="parameter">The Int or Bool parameter that changes outfits.</param>
        /// <param name="vr">True starts in VR with headset and controllers, false on the desktop.</param>
        /// <param name="tool">A pose tool on the avatar, or null if there is none.</param>
        /// <param name="storm">If not 0, do random things in quick succession instead of the steps, and look whether all is well once it is quiet. Another number, other things.</param>
        /// <param name="outfits">Value, label, and the expected height over the main shoe in millimetres (null = do not judge). The first one must be the main shoe.</param>
        public static void Run(string avatar, string parameter, bool vr, params (int value, string label, float? mm)[] outfits) => Run(avatar, parameter, vr, null, 0, outfits);
        public static void Run(string avatar, string parameter, bool vr, Tool tool, int storm, params (int value, string label, float? mm)[] outfits)
        {
            if (!EditorApplication.isPlaying) throw new InvalidOperationException("先进入 Play。");
            Application.runInBackground = true;
            Time.captureDeltaTime = 1f / 60; // the same frames every time, and as fast as the computer can
            Directory.CreateDirectory(Path.GetDirectoryName(Result));
            File.WriteAllText(Result, "");

            LyumaAv3Runtime me = UnityEngine.Object.FindObjectsOfType<LyumaAv3Runtime>().First(r => r.name == avatar);
            LyumaAv3Runtime Mirror() => UnityEngine.Object.FindObjectsOfType<LyumaAv3Runtime>().FirstOrDefault(r => r.name.StartsWith(avatar) && r.name.Contains("Mirror"));
            me.VRMode = vr; me.TrackingType = Tracking.HeadHands; // whatever an earlier run has left
            void Set(string name, float value)
            {
                if (me.IntToIndex.TryGetValue(name, out int i)) me.Ints[i].value = (int)value;
                else if (me.FloatToIndex.TryGetValue(name, out i)) { me.Floats[i].value = value; me.Floats[i].expressionValue = value; }
                else if (me.BoolToIndex.TryGetValue(name, out i)) me.Bools[i].value = value != 0;
                else throw new ArgumentException($"模型没有参数 {name}");
            }
            float Get(string name) => me.IntToIndex.TryGetValue(name, out int i) ? me.Ints[i].value : me.FloatToIndex.TryGetValue(name, out i) ? me.Floats[i].value : me.BoolToIndex.TryGetValue(name, out i) && me.Bools[i].value ? 1 : 0;

            // The mirror copy has no humanoid avatar in the emulator, so go by the path of the bone.
            var animator = me.GetComponent<Animator>();
            string path = AnimationUtility.CalculateTransformPath(animator.GetBoneTransform(HumanBodyBones.Hips), me.transform);
            float Hips(LyumaAv3Runtime r) => r && r.transform.Find(path) ? (r.transform.Find(path).position.y - r.transform.position.y) * 1000 : float.NaN;
            var limbs = new[] { HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Neck, HumanBodyBones.Head, HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot }
                .Select(animator.GetBoneTransform).Where(t => t).ToArray();
            Quaternion[] Pose() => limbs.Select(t => t.localRotation).ToArray();

            // Heights of the eyes one sees and of the viewpoint, in millimetres over where the viewpoint was uploaded.
            var uploaded = me.GetComponent<VRCAvatarDescriptor>().ViewPosition;
            float Eyes() => (me.transform.InverseTransformPoint(animator.GetBoneTransform(HumanBodyBones.Head).TransformPoint(me.IKTrackingOutputData.HeadRelativeViewPosition)).y - uploaded.y) * 1000;
            float headset = 1, target = 1, shift = 0; bool byViewpoint = false; const float Mark = 77; // the emulator overwrites the mark whenever somebody enters or leaves pose space
            void Follow()
            {
                headset = vr ? Mathf.MoveTowards(headset, target, 1.25f * Time.deltaTime) : target; // people do not jump
                var v = me.IKTrackingOutputData.ViewPosition;
                if (vr && me.TrackingType > Tracking.HeadHands) { shift = 0; v.z = Mark; me.IKTrackingOutputData.ViewPosition = v; } // no pose space there
                if (v.z != Mark)
                {
                    shift = v == uploaded ? 0 : (v.y - (vr ? headset : 1) * uploaded.y) * 1000;
                    v.z = Mark; me.IKTrackingOutputData.ViewPosition = v;
                }
                me.Upright = vr && byViewpoint ? Mathf.Clamp01(headset + shift / 1000 / uploaded.y) : headset;
            }
            float Viewpoint() => vr ? (headset - 1) * uploaded.y * 1000 + shift : shift;

            float zero = 0; // height of the hips in the main shoe
            var steps = new List<Step>();
            void Do(string label, Action act, float? mm = null, Eye eye = Eye.Head, int loops = 1, float seconds = 2, float within = 3, bool still = false, float? gains = null, Func<float, float> at = null, Func<string> also = null) =>
                steps.Add(new Step { label = label, act = act, mm = mm, eye = eye, loops = loops, seconds = seconds, within = within, still = still, gains = gains, headset = at, also = also });
            void Emote(int which) { if (me.IntToIndex.ContainsKey("VRCEmote")) Set("VRCEmote", which); }
            void Pose_(int value, float height) { Set(tool.height, height); Set(tool.pose, value); }
            bool raging = false; var tracking = me.TrackingType;
            void Calm()
            {
                raging = false; Time.captureDeltaTime = 1f / 60;
                target = 1; me.Velocity = Vector3.zero; me.Seated = me.InStation = me.AFK = false; me.Grounded = true; Emote(0);
                me.TrackingType = tracking;
                Set(BuildPass.Param, 1);
                if (tool != null) Pose_(0, 0);
            }

            var main = outfits[0]; var tall = outfits.OrderByDescending(o => o.mm ?? 0).First(); // the stances are tried in the tallest shoe
            void Main() => Set(parameter, main.value);
            void Tall() => Set(parameter, tall.value);
            if (storm != 0)
                for (int i = 0; i < 12; i++)
                {
                    var o = outfits[1 + i % (outfits.Length - 1)]; bool other = i % 2 == 1;
                    Do("storm " + (i + 1), () => { raging = true; byViewpoint = other; }, eye: Eye.Any, loops: Many, seconds: 4);
                    Do("calm", () => { Calm(); Main(); }, eye: Eye.Any, loops: Many, seconds: 3.5f); // one pose tool takes three seconds to get out of its own AFK pose
                    Do(o.label, () => Set(parameter, o.value), o.mm, loops: 2, seconds: 3);
                }
            else foreach (bool other in vr ? new[] { false, true } : new[] { false })
            {
                // Nothing at all happens before other shoes are worn for the first time.
                Do(main.label, () => { byViewpoint = other; Main(); }, main.mm, other ? Eye.Head : Eye.Stays, other ? 1 : 0, still: true);
                foreach (var o in outfits.Skip(1)) Do(o.label, () => Set(parameter, o.value), o.mm, still: true);
                Do(tall.label + " again", Tall, tall.mm, still: true);
                if (vr)
                {
                    // SteamVR seated or standing, a playspace mover, leaning over: the headset is not where VRChat expects it. The body is where it should be, so leave everything alone.
                    bool stoops = tool != null && tool.stoops;
                    Do("lean about", null, stoops ? null : tall.mm, tool == null ? Eye.Stays : Eye.Any, 0, 3, still: !stoops, at: t => 0.83f + 0.1f * Mathf.Sin(4 * t));
                    Do("upright", () => target = 1, tall.mm, loops: tool == null ? 0 : 1, seconds: 3, within: Risen);
                    // Moving the viewpoint now would take the lowered headset for the full height.
                    Do("low, main shoe", () => { target = 0.88f; Main(); }, main.mm, Eye.Stays, 0, still: true);
                    Do("low, back", Tall, tall.mm, Eye.Stays, 0, still: true);
                    Do("upright 2", () => target = 1, tall.mm);
                    // Look down at the new shoes as soon as one has seen them.
                    foreach (var (label, wear) in new (string, Action)[] { ("look, main shoe", Main), ("look, back", Tall) })
                        Do(label, wear, label == "look, back" ? tall.mm : main.mm, loops: 2, seconds: 3, within: Risen, still: true, at: t => t > 1.5f ? 1 : 1 - Mathf.Clamp((t - 0.45f) * 0.25f, 0, 0.12f));
                    Do("crouch", () => target = 0.5f, eye: Eye.Stays, loops: 0);
                    Do("crouch, main shoe", Main, eye: Eye.Stays, loops: 0);
                    Do("crouch, back", Tall, eye: Eye.Stays, loops: 0);
                    Do("prone", () => target = 0.3f, eye: Eye.Stays, loops: 0);
                    Do("prone, main shoe", Main, eye: Eye.Stays, loops: 0);
                    Do("prone, back", Tall, eye: Eye.Stays, loops: 0);
                    Do("stand up", () => target = 1, tall.mm, seconds: 3, within: Risen);
                    // Getting up slowly again and again must not raise the viewpoint a little more every time.
                    Do("up and down", null, tall.mm, loops: tool == null ? 0 : 3, seconds: 11.9f, within: Risen, at: t => 1 - 0.5f * ((t %= 4) < 0.4f ? t / 0.4f : Mathf.Pow(Mathf.Clamp01(1 - (t - 0.4f) / 2.4f), 2)));
                }
                else
                {
                    foreach (var (label, height) in new[] { ("C", 0.5f), ("C again", 1f), ("Z", 0.3f), ("Z again", 1f) })
                        Do(label, () => target = height, height == 1 ? tall.mm : null, loops: 2, seconds: 3, within: height == 1 ? 3 : 10);
                    foreach (var (label, height) in new[] { ("C C", 0.5f), ("Z Z", 0.3f) })
                        Do(label, () => target = 1, tall.mm, loops: 2, seconds: 3, at: t => t < 0.3f ? height : 1);
                    Do("C, main shoe", () => { target = 0.5f; Main(); }, loops: 2, seconds: 3, within: 10);
                    Do("C again, back", () => { target = 1; Tall(); }, tall.mm, loops: 2, seconds: 3);
                }
                // Whoever is away is posed by VRChat, so the viewpoint has to wait. The menu of SteamVR counts as being away, and the height of the headset is set there.
                if (vr) Do("low again", () => { target = 0.88f; Main(); }, main.mm, Eye.Stays, 0);
                Do("away", () => { me.AFK = true; target = 1; Main(); }, eye: tool == null ? Eye.Stays : Eye.Any, loops: 0, seconds: 3);
                Do("back again", () => me.AFK = false, main.mm, seconds: 4);
                Do("shoes, too", Tall, tall.mm);
                // The head sways while walking. In VR that waits; on the desktop it is followed and put right after stopping.
                Do("walk, main shoe", () => { me.Velocity = Vector3.forward * 2; Main(); }, eye: vr ? Eye.Stays : Eye.Any, loops: vr ? 0 : 1);
                Do("walk, back", Tall, eye: vr ? Eye.Stays : Eye.Any, loops: vr ? 0 : 1);
                Do("stop", () => me.Velocity = Vector3.zero, tall.mm);
                if (tool != null)
                    foreach (float height in new[] { 0, 0.5f })
                    {
                        // Other shoes raise the poses of the tool as well. In VR the tool may leave the viewpoint with the headset meanwhile, but after the pose it has to be right.
                        string pose = height > 0 ? "lifted pose" : "pose";
                        Do(pose, () => Pose_(tool.sitting, height), eye: Eye.Any, loops: Many);
                        Do(pose + ", main shoe", Main, eye: vr ? Eye.Any : Eye.Head, loops: Many, gains: main.mm - tall.mm, within: 10);
                        Do(pose + ", back", Tall, eye: vr ? Eye.Any : Eye.Head, loops: Many, gains: tall.mm - main.mm, within: 10);
                        Do(pose + " off", () => Pose_(0, 0), tall.mm, loops: Many, seconds: 3);
                    }
                // Somebody else is posing the body, and nobody says when it is over. Changing shoes again has to put everything right.
                Do("lie down", () => Emote(8), eye: Eye.Any, loops: 0);
                Do("lie, main shoe", Main, eye: Eye.Any, loops: 2);
                Do("get up", () => Emote(0), main.mm, Eye.Any, Many, 3);
                Do("shoes again", Tall, tall.mm);
                Do("sit", () => me.Seated = me.InStation = true, eye: Eye.Any, loops: 0);
                Do("leave the seat", () => me.Seated = me.InStation = false, tall.mm, loops: tool == null ? 1 : 2, seconds: 3); // a tool may drop the viewpoint by itself now
                if (vr)
                {
                    Do("full-body", () => me.TrackingType = Tracking.HeadHandsHipFeet, eye: Eye.Any, loops: 0, also: () =>
                        Get(Raise.Level) != 0 ? "LIFTED" : tall.mm != null && Mathf.Abs(Hips(me) / zero - Footwear.Factor(uploaded.y, tall.mm.Value / 1000)) > 0.002f ? "SIZE" : null);
                    Do("half-body", () => me.TrackingType = Tracking.HeadHands, tall.mm, seconds: 3);
                }
                Do("switch off", () => Set(BuildPass.Param, 0), main.mm, still: true);
                if (vr) Do("off, down and up", null, main.mm, Eye.Any, 0, 3, at: t => t < 0.6f ? 0.5f : 1);
                Do("switch on", () => Set(BuildPass.Param, 1), tall.mm, still: true);
            }

            // Reproducible, and different things at the same time.
            var dice = new System.Random(storm); float nextThing = 0;
            void Rage()
            {
                if (Time.time < nextThing) return;
                nextThing = Time.time + 0.03f + 0.4f * (float)dice.NextDouble();
                Time.captureDeltaTime = 1f / dice.Next(20, 145); // from a crowded world to a fast headset
                bool Coin() => dice.Next(2) == 0;
                switch (dice.Next(tool == null ? 9 : 11))
                {
                    case 0: case 1: case 2: Set(parameter, outfits[dice.Next(outfits.Length)].value); break;
                    case 3: target = new[] { 1, 1, 0.97f, 0.9f, 0.5f, 0.3f }[dice.Next(6)]; break;
                    case 4: me.Velocity = Coin() ? Vector3.zero : Vector3.forward * 2; break;
                    case 5: me.Seated = me.InStation = Coin(); break;
                    case 6: Set(BuildPass.Param, Coin() ? 1 : 0); break;
                    case 7: if (vr) me.TrackingType = Coin() ? Tracking.HeadHands : Tracking.HeadHandsHipFeet; else me.Grounded = Coin(); break;
                    case 8: if (Coin()) me.AFK = !me.AFK; else Emote(dice.Next(9)); break;
                    case 9: Set(tool.pose, Coin() ? 0 : tool.sitting); break;
                    case 10: Set(tool.height, Coin() ? 0 : 0.5f); break;
                }
            }

            // Who took the hips last? This tool takes nothing else, others take the rest of the body with them.
            // Some avatars have a seat controller that does so in its first state, and the emulator plays that once more after the seat, with or without this tool.
            var hips = Hold.NoChange; int rest = 0; bool alone = false;
            void Watch()
            {
                var ik = me.IKTrackingOutputData; int now = ((int)ik.trackingHead * 3 + (int)ik.trackingLeftHand) * 3 + (int)ik.trackingLeftFoot;
                if (ik.trackingHip != hips) { hips = ik.trackingHip; alone = now == rest; }
                rest = now;
            }

            // What changed during the step. Written out when it fails.
            float since = Time.time; var history = new List<string>(); var known = new Dictionary<string, string>();
            void Remember()
            {
                void Note(string name, string value) { if (!known.TryGetValue(name, out var old) || old != value) { known[name] = value; history.Add($"{Time.time - since:0.00} {name}={value}"); } }
                foreach (var name in new[] { Raise.Level, Raise.Align, Raise.Count }) Note(name, Get(name).ToString("0"));
                Note("Upright", me.Upright.ToString("0.0")); Note("view", shift.ToString("0")); Note("hips", hips == Hold.Animation ? alone ? "taken" : "taken with the rest" : "free");
            }

            var log = new StringBuilder($"{(vr ? "VR" : "desktop")}, {(tool == null ? "this tool alone" : "with a pose tool")}{(storm != 0 ? ", random events " + storm : "")}\nstep                 level  hips mm  mirror  eyes mm  view mm  loops    dip   turn  verdict\n");
            int at = -1, frame = -1, failed = 0, loops = 0; float start = 0, low = 0, high = 0, turn = 0, travel = 0, last = 0, shiftStart = 0, calls = 0;
            var was = Pose();
            void Begin()
            {
                start = low = high = last = Hips(me) - zero; loops = 0; turn = travel = 0; history.Clear();
                was = Pose(); shiftStart = shift; since = Time.time;
                steps[at].act?.Invoke();
            }
            void Judge(Step s)
            {
                float rise = Hips(me) - zero, mirror = Hips(Mirror()) - zero, eyes = Eyes(), view = Viewpoint();
                // Further down or up than both the old and the new height: the body bounced on the way.
                float dip = Mathf.Max((travel - Mathf.Abs(rise - start)) / 2, Mathf.Min(start, rise) - low, high - Mathf.Max(start, rise));
                var wrong = new List<string>();
                if (s.mm != null && Mathf.Abs(rise - s.mm.Value) >= 1) wrong.Add($"BODY NOT AT {s.mm}");
                // A pose that leans turns a little of the height sideways.
                if (s.gains != null && Mathf.Abs(rise - start - s.gains.Value) >= Mathf.Max(1, 0.05f * Mathf.Abs(s.gains.Value))) wrong.Add($"BODY ROSE {rise - start:0.0}, NOT {s.gains}");
                if (s.eye == Eye.Head && Mathf.Abs(view - eyes) >= s.within) wrong.Add("VIEW NOT AT THE HEAD");
                if (s.eye == Eye.Stays && Mathf.Abs(shift - shiftStart) >= 0.5f) wrong.Add("VIEW MOVED");
                if (loops > s.loops) wrong.Add("TOO OFTEN");
                if (s.mm != null && hips == Hold.Animation && alone) wrong.Add("HIPS NOT GIVEN BACK");
                if (float.IsNaN(mirror)) wrong.Add("NO MIRROR"); else if (s.mm != null && Mathf.Abs(mirror - rise) >= 1) wrong.Add("MIRROR");
                if (s.still && dip > Dip) wrong.Add("BOUNCED");
                if (s.still && turn > Turn) wrong.Add("POSE CHANGED");
                if (s.also?.Invoke() is string more) wrong.Add(more);
                if (wrong.Count > 0) { failed++; log.AppendLine("   " + string.Join("  ", history.Skip(Mathf.Max(0, history.Count - 60)))); }
                if (vr && storm == 0 && at == 0) log.AppendLine("-- Upright by the headset"); if (vr && storm == 0 && at == steps.Count / 2) log.AppendLine("-- Upright by the viewpoint");
                log.AppendLine($"{s.label,-20} {Get(Raise.Level),5} {rise,8:+0.0;-0.0;0} {mirror,7:+0.0;-0.0;0} {eyes,8:+0.0;-0.0;0} {view,8:+0.0;-0.0;0} {loops,6} {(s.still ? dip : 0),6:0.0} {(s.still ? turn : 0),6:0.0}  {(wrong.Count > 0 ? string.Join(", ", wrong) : s.mm == null && s.gains == null && s.eye == Eye.Any ? "-" : "ok")}");
            }
            void Tick()
            {
                if (!EditorApplication.isPlaying || !me) { Time.captureDeltaTime = 0; EditorApplication.update -= Tick; return; }
                EditorApplication.QueuePlayerLoopUpdate();
                if (Time.frameCount == frame) return;
                frame = Time.frameCount;
                if (at >= 0 && steps[at].headset != null) target = steps[at].headset(Time.time - since);
                if (raging) Rage();
                Follow();
                Watch(); Remember();
                float now = Hips(me) - zero;
                travel += Mathf.Abs(now - last); last = now; low = Mathf.Min(low, now); high = Mathf.Max(high, now);
                float count = Get(Raise.Count); if (count == 1 && calls != 1) loops++; calls = count;
                for (int i = 0; i < limbs.Length; i++) turn = Mathf.Max(turn, Quaternion.Angle(was[i], limbs[i].localRotation));
                if (at < 0)
                {
                    // The main shoe is worn from the start. Wait for the avatar to load, then measure everything from here.
                    if (Time.time - since < 2) return;
                    zero = Hips(me); at = 0; Begin(); return;
                }
                if (Time.time - since < steps[at].seconds) return;
                Judge(steps[at]);
                if (++at < steps.Count) { Begin(); return; }
                Time.captureDeltaTime = 0; EditorApplication.update -= Tick;
                log.AppendLine(failed == 0 ? "PASS" : $"FAIL {failed}");
                File.WriteAllText(Result, log.ToString());
                if (failed == 0) Debug.Log("[ShoeHeightSync probe]\n" + log); else Debug.LogError("[ShoeHeightSync probe]\n" + log);
            }
            Main();
            EditorApplication.update += Tick;
        }
    }
}
#endif
