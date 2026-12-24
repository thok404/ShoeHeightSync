using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;
using Mode = UnityEditor.Animations.AnimatorConditionMode;
using Tracking = VRC.SDKBase.VRC_AnimatorTrackingControl.TrackingType;
using Type = UnityEngine.AnimatorControllerParameterType;

namespace ShoeHeightSync
{
    internal static class When
    {
        public static void Declare(this VirtualAnimatorController c, string name, Type type, float value = 0)
        {
            if (!c.Parameters.ContainsKey(name))
                c.SetParameter(name, new AnimatorControllerParameter { name = name, type = type, defaultFloat = value, defaultInt = (int)value, defaultBool = value > 0.5f });
        }

        public static bool IsNumber(this VirtualAnimatorController c, string name) => c.Parameters[name].type == Type.Float || c.Parameters[name].type == Type.Int;
        public static AnimatorCondition Is(this VirtualAnimatorController c, string name, bool on)
        {
            switch (c.Parameters[name].type)
            {
                case Type.Float: return new AnimatorCondition { parameter = name, mode = on ? Mode.Greater : Mode.Less, threshold = 0.5f };
                case Type.Int: return new AnimatorCondition { parameter = name, mode = on ? Mode.NotEqual : Mode.Equals, threshold = 0 };
                default: return new AnimatorCondition { parameter = name, mode = on ? Mode.If : Mode.IfNot };
            }
        }
        public static AnimatorCondition Above(this VirtualAnimatorController c, string name, float v) =>
            new AnimatorCondition { parameter = name, mode = Mode.Greater, threshold = c.Parameters[name].type == Type.Int ? Mathf.Floor(v) : v };
        public static AnimatorCondition Below(this VirtualAnimatorController c, string name, float v) =>
            new AnimatorCondition { parameter = name, mode = Mode.Less, threshold = c.Parameters[name].type == Type.Int ? Mathf.Ceil(v) : v };
        public static VirtualStateTransition To(VirtualState state, float duration, params AnimatorCondition[] when)
        {
            var t = VirtualStateTransition.Create();
            t.SetDestination(state); t.CanTransitionToSelf = false; t.ExitTime = null; t.HasFixedDuration = true; t.Duration = duration;
            t.Conditions = when.ToImmutableList();
            return t;
        }
        public static VirtualStateTransition After(VirtualState state, float exitTime)
        {
            var t = To(state, 0); t.ExitTime = exitTime; return t;
        }
    }

    // Height is a displacement, never a replacement pose. Do not write IK goals or Upright. The hips are the only thing
    // taken from tracking, in VR, for the third of a second in which the viewpoint moves. See ViewLayer.
    internal static class Raise
    {
        const string P = BuildPass.Param;
        public const string Level = P + "/Level", Busy = P + "/Busy", Held = P + "/HipsHeld", Applied = P + "/ViewLevel"; // Busy, Held: another tool has the viewpoint, or the hips. Applied: the level the viewpoint is at
        const string Clock = P + "/Clock", Own = P + "/ViewOwned";
        const string Still = P + "/Still", Calm = P + "/Calm", Count = P + "/Count", Posed = P + "/Posed";
        const float Blend = .18f;
        const int Unknown = 255;          // Applied, while the viewpoint is on its way
        const int Enters = 14;            // pose tools repeat it as often: one call is not reliable while the IK is blending
        const float Step = .02f;          // Enters * Step has to be longer than Blend, so the last call sees the final height
        const float SettleSeconds = .4f;  // for the standing pose to blend in after walking, crouching or another tool's pose
        const float Upstanding = .95f, NotUpstanding = .93f; // Upright. Below, somebody bends down or has moved the headset, which has to stay as it is
        const float AlmostUpright = .995f; // the most that is asked for. Nobody stands as straight as that all the time, but everybody now and then
        const float Slack = .005f;         // how much less upright the wearer may get while the viewpoint is moving
        public static VRCAvatarParameterDriver Drive(bool localOnly, params VRC_AvatarParameterDriver.Parameter[] what)
        {
            var d = ScriptableObject.CreateInstance<VRCAvatarParameterDriver>();
            d.localOnly = localOnly; d.parameters = what.ToList(); return d;
        }
        public static VRC_AvatarParameterDriver.Parameter Set(string name, float value) =>
            new VRC_AvatarParameterDriver.Parameter { type = VRC_AvatarParameterDriver.ChangeType.Set, name = name, value = value };
        static VRCAnimatorTemporaryPoseSpace PoseSpace(bool enter)
        {
            var b = ScriptableObject.CreateInstance<VRCAnimatorTemporaryPoseSpace>();
            b.enterPoseSpace = enter; b.fixedDelay = true; b.delayTime = 0; return b;
        }
        static VRCAnimatorTrackingControl Hips(Tracking to)
        {
            var b = ScriptableObject.CreateInstance<VRCAnimatorTrackingControl>(); b.trackingHip = to; return b;
        }
        static VRC_AvatarParameterDriver.Parameter Add(string name, float value) =>
            new VRC_AvatarParameterDriver.Parameter { type = VRC_AvatarParameterDriver.ChangeType.Add, name = name, value = value };
        public static string Install(AnimatorServicesContext asc, VRCAvatarDescriptor avatar, Animator animator, IReadOnlyList<float> offsets)
        {
            if (!asc.ControllerContext.Controllers.TryGetValue(VRCAvatarDescriptor.AnimLayerType.Base, out var c) || c == null) return Ui.BaseError;
            foreach (var (name, type) in new[] { ("IsLocal", Type.Bool), ("Seated", Type.Bool), ("InStation", Type.Bool), ("AFK", Type.Bool),
                ("VRCEmote", Type.Int), (Level, Type.Int), (Busy, Type.Bool), (Held, Type.Bool), (Applied, Type.Int), (Own, Type.Bool), (Clock, Type.Float),
                ("VRMode", Type.Int), ("Upright", Type.Float), ("Grounded", Type.Bool), ("VelocityMagnitude", Type.Float), (Still, Type.Float), (Calm, Type.Float), (Count, Type.Int) }) c.Declare(name, type);
            if (c.Parameters[Level].type != Type.Int || c.Parameters[Applied].type != Type.Int) return Ui.TypeError;
            WatchOthers(asc); // before adding our own
            float unit = 1 / (animator.humanScale * animator.transform.lossyScale.y);
            var locomotion = c.Layers.FirstOrDefault(l => l.SyncedLayerIndex < 0 && l.StateMachine != null);
            if (locomotion == null) return Ui.LayerError;
            var posed = WatchPoses(c, locomotion);
            var mask = new AvatarMask();
            for (var i = 0; i < (int)AvatarMaskBodyPart.LastBodyPart; i++) mask.SetHumanoidBodyPartActive((AvatarMaskBodyPart)i, i == (int)AvatarMaskBodyPart.Root);
            var rootOnly = asc.ControllerContext.CloneContext.Clone(mask);
            rootOnly.Name = "ShoeHeight Root";
            Object.DestroyImmediate(mask);
            // RootT is in the current humanoid frame. Put the translation between reciprocal
            // rotations so blending a prone pose does not turn a lift into forward motion.
            Frame(c, locomotion, rootOnly, true);
            BodyLayer(c, offsets.Select(o => o * unit).ToList());
            Frame(c, locomotion, rootOnly, false);
            var poses = DesktopSignals(c, locomotion);
            StillLayers(c, poses, posed);
            ViewLayer(c, offsets, avatar.ViewPosition.y, poses);
            return null;
        }
        /// <summary>
        /// Sitting and posing tools use the same pose space. Learn when they take it and when they are done with it.
        /// Many of them also leave it whenever the avatar is back in a plain standing pose, whether they had moved the viewpoint or not.
        /// That would drop the viewpoint of the shoes after every crouch in VR, so leaving is left to our own layer, which does it when they had.
        /// Seats always move the viewpoint, so the sitting layer keeps its own. It may come a second after the seat was left, when the tool is long done with everything else,
        /// so it also tells that the viewpoint is back where it was uploaded.
        /// Also note who has the hips: some tools hold them in place while standing, and that must outlast a change of shoes.
        /// </summary>
        static void WatchOthers(AnimatorServicesContext asc)
        {
            foreach (var pair in asc.ControllerContext.Controllers.Where(p => p.Key is VRCAvatarDescriptor.AnimLayerType).ToList())
            {
                var c = pair.Value; bool seats = Equals(pair.Key, VRCAvatarDescriptor.AnimLayerType.Sitting);
                foreach (var state in c.Layers.Where(l => l.StateMachine != null).SelectMany(l => l.StateMachine.AllStates()).Distinct()) state.Behaviours = Noted(state.Behaviours);
                // A synced layer has behaviours of its own for the states of another layer.
                foreach (var layer in c.Layers.Where(l => l.SyncedLayerIndex >= 0 && l.SyncedLayerBehaviourOverrides != null).ToList())
                    layer.SyncedLayerBehaviourOverrides = layer.SyncedLayerBehaviourOverrides.ToImmutableDictionary(o => o.Key, o => Noted(o.Value));

                ImmutableList<StateMachineBehaviour> Noted(ImmutableList<StateMachineBehaviour> all)
                {
                    var hips = all.OfType<VRCAnimatorTrackingControl>().LastOrDefault(b => b.trackingHip != Tracking.NoChange);
                    if (hips)
                    {
                        c.Declare(Held, Type.Bool);
                        all = all.Add(Drive(true, Set(Held, hips.trackingHip == Tracking.Animation ? 1 : 0)));
                    }
                    var last = all.OfType<VRCAnimatorTemporaryPoseSpace>().LastOrDefault();
                    if (!last) return all;
                    c.Declare(Busy, Type.Bool);
                    if (last.enterPoseSpace) return all.Add(Drive(true, Set(Busy, 1)));
                    if (!seats) return all.RemoveAll(b => b is VRCAnimatorTemporaryPoseSpace).Add(Drive(true, Set(Busy, 0)));
                    c.Declare(Applied, Type.Int);
                    return all.Add(Drive(true, Set(Busy, 0), Set(Applied, 0)));
                }
            }
        }
        /// <summary>
        /// Pose tools play sitting or lying poses over the standing one while the headset stays up. In VR many of them leave the viewpoint alone then, so <see cref="Busy"/> does not tell.
        /// The head of such a pose is not where the wearer is, so note while one is playing. Standing poses of theirs are fine.
        /// </summary>
        static List<string> WatchPoses(VirtualAnimatorController c, VirtualLayer main)
        {
            var found = new List<string>();
            // The weight of the standing state tells enough about a locomotion layer that has one, see StillLayer.
            bool known = Stances(c, main) != null;
            foreach (var layer in c.Layers.Where(l => !(known && l == main) && l.StateMachine != null && l.SyncedLayerIndex < 0 && l.DefaultWeight > 0 && l.BlendingMode == AnimatorLayerBlendingMode.Override).ToList())
            {
                var states = layer.StateMachine.AllStates().Distinct().ToList();
                var low = new HashSet<VirtualState>(states.Where(s => IsLow(c, s.Motion)));
                if (low.Count == 0) continue;
                var name = Posed + (found.Count + 1);
                found.Add(name);
                c.Declare(name, Type.Bool);
                foreach (var state in states) state.Behaviours = state.Behaviours.Add(Drive(true, Set(name, low.Contains(state) ? 1 : 0)));
            }
            return found;
        }
        /// <summary>Whether a motion poses the body with its centre anywhere but at standing height.</summary>
        static bool IsLow(VirtualAnimatorController c, VirtualMotion motion)
        {
            var clip = Resting(c, motion);
            var centre = clip?.GetFloatCurve("", typeof(Animator), "RootT.y");
            if (centre == null || centre.length == 0) return false;
            float y = centre.Evaluate(0) - clip.Settings.level;
            return y < .85f || y > 1.15f;
        }
        /// <summary>What a blend tree plays while its parameters are at their defaults. Height sliders of pose tools are trees with copies of the same pose further up.</summary>
        static VirtualClip Resting(VirtualAnimatorController c, VirtualMotion motion)
        {
            while (motion is VirtualBlendTree tree)
            {
                float Default(string name) => name != null && c.Parameters.TryGetValue(name, out var p) ? p.defaultFloat : 0;
                float x = Default(tree.BlendParameter), y = Default(tree.BlendParameterY);
                motion = tree.Children.OrderBy(m => tree.BlendType == BlendTreeType.Simple1D ? Mathf.Abs(m.Threshold - x) : (m.Position - new Vector2(x, y)).sqrMagnitude).FirstOrDefault()?.Motion;
            }
            return motion as VirtualClip;
        }

        static VirtualLayer Layer(VirtualAnimatorController c, string name)
        {
            var layer = c.AddLayer(new LayerPriority(100000), name); layer.DefaultWeight = 1; return layer;
        }
        static AnimatorCondition Index(string name, int i, bool equal = true) =>
            new AnimatorCondition { parameter = name, mode = equal ? Mode.Equals : Mode.NotEqual, threshold = i };

        const string Seen = P + "/DesktopSeen";
        static readonly string[] Names = { "Standing", "Crouching", "Prone" };
        /// <summary>The states of a locomotion layer that is built like the one of VRChat, or null.</summary>
        static VirtualState[] Stances(VirtualAnimatorController c, VirtualLayer main)
        {
            var states = main.StateMachine.AllStates().Distinct().ToArray();
            return c.Parameters["Upright"].type == Type.Float && Names.All(n => states.Count(s => s.Name == n) == 1) ? states : null;
        }
        // Read the actual three locomotion state weights, not the requested Upright. Desktop C/Z can
        // cross an intermediate state and blend for more than one transition before the head settles.
        // Never classify unknown custom poses, never modify the source state or replay its behaviours.
        static string[] DesktopSignals(VirtualAnimatorController c, VirtualLayer main)
        {
            var states = Stances(c, main);
            if (states == null) return new string[0];
            c.Declare(Seen, Type.Int);
            var keys = Names.Select(n => P + "/Desktop/" + n).ToArray();
            foreach (var key in keys) c.Declare(key, Type.Float);
            var read = Layer(c, "ShoeHeight Desktop weights");
            read.SyncedLayerIndex = main.VirtualLayerIndex;
            read.SyncedLayerAffectsTiming = false;
            read.SyncedLayerBehaviourOverrides = states.ToImmutableDictionary(s => s, s => ImmutableList<StateMachineBehaviour>.Empty);
            read.SyncedLayerMotionOverrides = states.ToImmutableDictionary(s => s, s => {
                var clip = VirtualClip.Create("Desktop weight " + s.Name);
                for (int i = 0; i < keys.Length; i++) clip.SetFloatCurve("", typeof(Animator), keys[i], AnimationCurve.Constant(0, 1, s.Name == Names[i] ? 1 : 0));
                return (VirtualMotion)clip;
            });
            return keys;
        }

        /// <summary>
        /// Calm = 1 while the wearer does not move and no other tool plays a pose, for long enough to have blended in. The desktop may move the viewpoint then: the head does not sway and is where it will stay.
        /// Still = 1 while the wearer is calm and stands upright, too.
        /// In VR that is the only time to move the viewpoint. Judging by what pose tools do and by reports of players, VRChat then takes the headset, wherever it is, for the head
        /// of the pose being played. Bent knees, a lowered playspace or seated play would be taken for the full height, and be wrong as soon as they end.
        /// </summary>
        static void StillLayers(VirtualAnimatorController c, string[] poses, List<string> posed)
        {
            var needs = new List<(AnimatorCondition start, AnimatorCondition stop)> {
                (c.Below("VelocityMagnitude", .05f), c.Above("VelocityMagnitude", .05f)), (c.Is("Grounded", true), c.Is("Grounded", false)) };
            foreach (var other in new[] { "Seated", "InStation", "AFK", "VRCEmote" }.Concat(posed)) needs.Add((c.Is(other, false), c.Is(other, true)));
            Settled(c, Calm, needs);
            needs.Add((c.Above("Upright", Upstanding), c.Below("Upright", NotUpstanding)));
            if (poses.Length != 0) needs.Add((c.Above(poses[0], .999f), c.Below(poses[0], .99f)));
            Settled(c, Still, needs);
        }
        /// <summary>A layer that sets the parameter to 1 once all needs have been met for <see cref="SettleSeconds"/>, and to 0 at once when one is not.</summary>
        static void Settled(VirtualAnimatorController c, string parameter, List<(AnimatorCondition start, AnimatorCondition stop)> needs)
        {
            var machine = Layer(c, "ShoeHeight " + parameter.Substring(P.Length + 1)).StateMachine;
            VirtualState State(string name, float value, float seconds)
            {
                var clip = VirtualClip.Create(name);
                clip.SetFloatCurve("", typeof(Animator), parameter, AnimationCurve.Constant(0, seconds, value));
                var s = machine.AddState(name, clip); s.WriteDefaultValues = false; return s;
            }
            var moving = State("Moving", 0, 1); var settling = State("Settling", 0, SettleSeconds); var still = State("Settled", 1, 1);
            machine.DefaultState = moving;
            moving.Transitions = ImmutableList.Create(When.To(settling, 0, needs.Select(n => n.start).ToArray()));
            settling.Transitions = needs.Select(n => When.To(moving, 0, n.stop)).Append(When.After(still, 1)).ToImmutableList();
            still.Transitions = needs.Select(n => When.To(moving, 0, n.stop)).ToImmutableList();
        }

        // Keep shoe lift continuous. On desktop only, let native locomotion own the view during
        // a stance transition, then sample the final head even when a double tap returns to the start.
        // In VR do what the height slider of pose tools does: enter pose space over and over while the
        // body moves, with the hips following the animation, so body and view arrive together.
        /// <param name="offsets">For each level how much higher it is than the main shoe, in metres.</param>
        /// <param name="eyes">Height of the uploaded viewpoint in metres.</param>
        static void ViewLayer(VirtualAnimatorController c, IReadOnlyList<float> offsets, float eyes, string[] poses)
        {
            int levels = offsets.Count;
            // Moving the viewpoint puts it right for the shoes, but seems to swallow whatever the headset is below full height at that moment.
            // So in VR wait until that is less than what is wrong now. Otherwise it would be better not to move it at all.
            float Upright(float metres) => Mathf.Clamp(1 - Mathf.Abs(metres) / eyes, Upstanding, AlmostUpright);
            var machine = Layer(c, "ShoeHeight View").StateMachine;
            VirtualState State(string name, float seconds, params StateMachineBehaviour[] behaviours)
            {
                var clip = VirtualClip.Create(name);
                clip.SetFloatCurve("", typeof(Animator), Clock, AnimationCurve.Constant(0, seconds, 0));
                var s = machine.AddState(name, clip); s.WriteDefaultValues = false;
                s.Behaviours = behaviours.ToImmutableList(); return s;
            }
            var boot = State("Loading", 1.5f);
            var watch = State("Watch height", 1);
            var yieldToTool = State("External pose", 1, Drive(true, Set(Own, 0), Set(Applied, 0)));
            // The same, when the tool came while the body was still on its way: what it took for the height of the head is not the final one.
            var tooEarly = State("External pose, body moving", 1, Drive(true, Set(Own, 0), Set(Applied, 0)));
            // Also leaves pose space for a tool that has finished, see WatchOthers. The shoes then get their viewpoint back from here.
            // Never touches the hips: they may belong to the tool, and ours have been given back on the way out of Follow.
            var clear = State("Release view", .06f, PoseSpace(false), Drive(true, Set(Own, 0), Set(Applied, 0)));
            machine.DefaultState = boot;
            // A tool may have come and gone while loading, so start by clearing.
            var loaded = When.After(clear, 1); loaded.Conditions = ImmutableList.Create(c.Is("IsLocal", true));
            boot.Transitions = ImmutableList.Create(When.To(yieldToTool, 0, c.Is("IsLocal", true), c.Is(Busy, true)), loaded);
            var toolDone = new[] { c.Is(Busy, false), c.Is("Seated", false), c.Is("InStation", false) };
            var toolStops = new[] { c.Is(Busy, false), c.Is("Seated", true), c.Is("InStation", true) };
            // The tool has put the viewpoint at the head of its pose, at the height of the shoes worn then.
            // For other shoes do it again, as if its own height slider had moved. The hips stay as the tool has set them.
            var held = Enumerable.Range(0, levels).Select(n => State("In a tool's pose " + n, 1)).ToArray();
            var again = held.Select((h, n) => {
                var start = State("Tool pose " + n, 2 * Step, PoseSpace(true), Drive(true, Set(Count, 0)));
                Follow(start, toolStops.Select(x => When.To(yieldToTool, 0, x)).Append(When.To(h, 0, Index(Level, n, false))), new[] { Then(h) });
                return start;
            }).ToArray();
            for (var n = 0; n < levels; n++)
                held[n].Transitions = again.Select((follow, to) => (follow, to)).Where(x => x.to != n)
                    .Select(x => When.To(x.follow, 0, Index(Level, x.to), c.Is(Busy, true), c.Is("Seated", false), c.Is("InStation", false)))
                    .Prepend(When.To(clear, 0, toolDone)).ToImmutableList();
            yieldToTool.Transitions = held.Select((h, n) => When.To(h, 0, Index(Level, n))).Prepend(When.To(clear, 0, toolDone)).ToImmutableList();
            tooEarly.Transitions = again.Select((follow, n) => When.To(follow, 0, Index(Level, n), c.Is("Seated", false), c.Is("InStation", false))).Concat(yieldToTool.Transitions.Skip(1).Select(t => When.To(t.DestinationState, 0, t.Conditions.ToArray())))
                .Prepend(When.To(clear, 0, toolDone)).ToImmutableList();
            // Ways out of Follow. The hips go back to tracking, unless another tool has them by now.
            AnimatorCondition free = c.Is(Held, false), taken = c.Is(Held, true);
            var interrupted = State("Interrupted", Step, Hips(Tracking.Tracking));
            interrupted.Transitions = ImmutableList.Create(When.After(watch, 1));
            var handover = State("Hand over", Step, Hips(Tracking.Tracking));
            handover.Transitions = ImmutableList.Create(When.After(tooEarly, 1));
            clear.Transitions = ImmutableList.Create(When.After(watch, 1));
            var ready = new[] { c.Is("IsLocal", true), c.Is("Seated", false), c.Is("InStation", false), c.Is("AFK", false), c.Is("VRCEmote", false) };
            var blocked = new[] { c.Is("IsLocal", false), c.Is("Seated", true), c.Is("InStation", true), c.Is("AFK", true), c.Is("VRCEmote", true) };
            // The head sways and leans while walking, and follows the poses of other tools. A sample of that would stay until the next change.
            AnimatorCondition calm = c.Is(Calm, true), restless = c.Is(Calm, false);
            if (poses.Length != 0)
            {
                // Catch the input edge even during a shoe debounce or a just-entered sample. Exit once,
                // before the target has weight. Clearing Applied invalidates the sample, not the shoe level.
                // Never exit somebody else's pose space. No reaction to continuous VR Upright changes.
                var native = State("Desktop native transition", .02f, PoseSpace(false),
                    Drive(true, Set(Own, 0), Set(Applied, 0), Set(Seen, 0)));
                native.Transitions = ImmutableList.Create(When.After(watch, 1));
                var exit = ImmutableList.CreateBuilder<VirtualStateTransition>();
                var ours = ready.Concat(new[] { c.Is("VRMode", false), c.Is(Own, true), c.Is(Busy, false) });
                for (int p = 0; p < poses.Length; p++)
                {
                    var other = ours.Append(Index(Seen, p + 1, false));
                    exit.Add(When.To(native, 0, other.Concat(Request(p)).ToArray()));
                }
                machine.AnyStateTransitions = exit.ToImmutable();
            }
            var pick = ImmutableList.CreateBuilder<VirtualStateTransition>();
            pick.Add(When.To(yieldToTool, 0, c.Is("IsLocal", true), c.Is(Busy, true)));
            for (var i = 0; i < levels; i++)
            {
                var due = ready.Append(Index(Level, i)).Append(Index(Applied, i, false));
                if (i != 0)
                {
                    var arrived = State("Arrived " + i, Step, PoseSpace(true), Hips(Tracking.Tracking), Drive(true, Set(Applied, i)));
                    var arrivedHeld = State($"Arrived {i} held", Step, PoseSpace(true), Drive(true, Set(Applied, i)));
                    arrived.Transitions = ImmutableList.Create(When.After(watch, 1)); arrivedHeld.Transitions = ImmutableList.Create(When.After(watch, 1));
                    var began = Drive(true, Set(Count, 0), Set(Applied, Unknown), Set(Own, 1));
                    VirtualState follow = State("Follow " + i, 2 * Step, PoseSpace(true), Hips(Tracking.Animation), began),
                        followHeld = State($"Follow {i} held", 2 * Step, PoseSpace(true), Object.Instantiate(began));
                    float self = Mathf.Abs(offsets[i]), upright = Upright(self);
                    // Bent too far on the way. Stay upright for a while before the next try, or somebody nodding would have the hips taken again and again.
                    var bent = State("Bent " + i, Step, Hips(Tracking.Tracking)); var straighten = State("Straighten " + i, SettleSeconds);
                    bent.Transitions = ImmutableList.Create(When.After(straighten, 1));
                    var ways = new[] { (c.Is(Busy, true), handover, tooEarly), (c.Is(Still, false), interrupted, watch), (Index(Level, i, false), interrupted, watch), (c.Below("Upright", upright - Slack), bent, straighten) }
                        .SelectMany(w => new[] { When.To(w.Item2, 0, w.Item1, free), When.To(w.Item3, 0, w.Item1, taken) }).ToList();
                    // A seat left a second ago may say in between that the viewpoint is back, see WatchOthers. It is not, after the next time.
                    Follow(follow, ways, new[] { Then(arrived, free), Then(arrivedHeld, taken) }, followHeld, Set(Applied, Unknown));
                    // Without standing upright the viewpoint can still go back to where it was uploaded. That is right for the main shoe, and may be nearer than where it is now.
                    var letGo = State("Let go " + i, Blend + .09f);
                    var over = blocked.Append(Index(Level, i, false)).Select(stop => When.To(watch, 0, stop)).Prepend(When.To(tooEarly, 0, c.Is(Busy, true))).ToList();
                    straighten.Transitions = over.Append(When.To(watch, 0, c.Is(Still, false))).Append(When.To(letGo, 0, c.Below("Upright", upright))).Append(When.After(watch, 1)).ToImmutableList();
                    letGo.Transitions = over.Select(t => When.To(t.DestinationState, 0, t.Conditions.ToArray()))
                        .Append(When.To(straighten, 0, c.Is(Still, true), c.Above("Upright", upright))).Append(When.After(clear, 1)).ToImmutableList();
                    foreach (var from in Enumerable.Range(0, levels).Where(l => l != i).Append(Unknown))
                    {
                        float far = from == Unknown ? self : Mathf.Abs(offsets[i] - offsets[from]);
                        var here = ready.Concat(new[] { Index(Level, i), Index(Applied, from), c.Is("VRMode", true) }).ToArray();
                        foreach (var (begin, whose) in new[] { (follow, free), (followHeld, taken) })
                            pick.Add(When.To(begin, 0, here.Concat(new[] { c.Is(Still, true), c.Above("Upright", Upright(Mathf.Min(self, far))), whose }).ToArray()));
                        if (from != Unknown && self + .001f > far) continue;
                        pick.Add(When.To(letGo, 0, here.Append(c.Below("Upright", upright + .0001f)).ToArray())); // one of the two must always be open
                        if (from != Unknown) pick.Add(When.To(letGo, 0, here.Append(c.Is(Still, false)).ToArray()));
                    }
                    due = due.Append(c.Is("VRMode", false)).Append(calm);
                }
                var wait = State("Settle " + i, Blend + .09f);
                pick.Add(When.To(wait, 0, due.ToArray()));
                var tests = ImmutableList.CreateBuilder<VirtualStateTransition>();
                tests.Add(When.To(tooEarly, 0, c.Is(Busy, true)));
                foreach (var stop in blocked.Append(Index(Level, i, false))) tests.Add(When.To(watch, 0, stop));
                if (i != 0) tests.Add(When.To(watch, 0, restless));
                if (i == 0) tests.Add(When.After(clear, 1));
                else
                {
                    var capture = State("Sample " + i, .04f, PoseSpace(true), Drive(true, Set(Applied, i), Set(Own, 1)));
                    capture.Transitions = ImmutableList.Create(When.After(watch, 1));
                    if (poses.Length == 0) tests.Add(When.After(capture, 1));
                    else
                    {
                        // A level change during a pose blend must not sample the intermediate head.
                        var route = State("Ready " + i, 1);
                        tests.Add(When.After(route, 1));
                        var dispatch = tests.Skip(1).Take(tests.Count - 2).Prepend(When.To(yieldToTool, 0, c.Is(Busy, true))).ToImmutableList().ToBuilder();
                        for (int p = 0; p < poses.Length; p++)
                        {
                            var take = State($"Sample {i} pose {p + 1}", .04f, PoseSpace(true),
                                Drive(true, Set(Applied, i), Set(Own, 1), Set(Seen, p + 1)));
                            take.Transitions = ImmutableList.Create(When.After(watch, 1));
                            var stable = State($"Desktop stable {i} pose {p + 1}", 1);
                            var target = Request(p).Append(c.Above(poses[p], .999f)).ToArray();
                            dispatch.Add(When.To(stable, 0, target));
                            // Validate again after the blend. A second input, an outfit change, a station
                            // or another tool can invalidate the candidate without ever sampling it.
                            var valid = ready.Concat(target).Concat(new[] { c.Is("VRMode", false),
                                c.Is(Busy, false), calm, Index(Level, i) });
                            // One more Animator evaluation instead of a fixed settling delay.
                            stable.Transitions = ImmutableList.Create(When.To(take, 0, valid.ToArray()), When.After(route, .001f));
                        }
                        // A different custom pose might never reach a known state. Stay hands-off there.
                        route.Transitions = dispatch.ToImmutable();
                    }
                }
                wait.Transitions = tests.ToImmutable();
            }
            watch.Transitions = pick.ToImmutable();

            VirtualStateTransition Then(VirtualState to, params AnimatorCondition[] when) { var t = When.After(to, 1); t.Conditions = when.ToImmutableList(); return t; }

            // From a start on, enters pose space over and over until the body has certainly arrived, then takes one of the ways in "done". Those in "ways" are open all the time.
            void Follow(VirtualState start, IEnumerable<VirtualStateTransition> ways, VirtualStateTransition[] done, VirtualState otherStart = null, params VRC_AvatarParameterDriver.Parameter[] always)
            {
                var one = State(start.Name + " A", Step, PoseSpace(true), Drive(true, always.Prepend(Add(Count, 1)).ToArray()));
                var two = State(start.Name + " B", Step, PoseSpace(true), Drive(true, always.Prepend(Add(Count, 1)).ToArray()));
                VirtualStateTransition Copy(VirtualStateTransition t, params AnimatorCondition[] more)
                {
                    var copy = When.To(t.DestinationState, 0, t.Conditions.Concat(more).ToArray()); copy.ExitTime = t.ExitTime; return copy;
                }
                foreach (var (here, next) in new[] { (start, one), (otherStart, one), (one, two), (two, one) }.Where(x => x.Item1 != null))
                {
                    var leave = ways.Select(t => Copy(t));
                    if (next == one && here != two) leave = leave.Append(Then(next));
                    else leave = leave.Concat(done.Select(t => Copy(t, c.Above(Count, Enters - 1)))).Append(Then(next, c.Below(Count, Enters)));
                    here.Transitions = leave.ToImmutableList();
                }
            }

            // Desktop inputs are 1 / .60 / .35. Guard against an intermediate crouch during direct Z.
            AnimatorCondition[] Request(int pose)
            {
                if (pose == 0) return new[] { c.Above("Upright", .8f) };
                if (pose == 2) return new[] { c.Below("Upright", .43f) };
                return new[] { c.Above("Upright", .43f), c.Below("Upright", .8f) };
            }
        }

        static void Frame(VirtualAnimatorController c, VirtualLayer main, VirtualAvatarMask rootOnly, bool undo)
        {
            var frame = Layer(c, undo ? "ShoeHeight To floor" : "ShoeHeight From floor");
            frame.BlendingMode = AnimatorLayerBlendingMode.Additive;
            frame.AvatarMask = rootOnly;
            frame.SyncedLayerIndex = main.VirtualLayerIndex;
            frame.SyncedLayerAffectsTiming = false;
            var states = main.StateMachine.AllStates().Distinct().ToArray();
            var cache = new Dictionary<VirtualMotion, VirtualMotion>();
            VirtualClip identity = null;
            identity = Rotation(null);
            frame.SyncedLayerBehaviourOverrides = states.ToImmutableDictionary(s => s, s => ImmutableList<StateMachineBehaviour>.Empty);
            frame.SyncedLayerMotionOverrides = states.ToImmutableDictionary(s => s, s => Project(s.Motion));

            VirtualMotion Project(VirtualMotion motion)
            {
                if (motion == null) return identity;
                if (cache.TryGetValue(motion, out var known)) return known;
                if (motion is VirtualClip source) return cache[motion] = Rotation(source);
                if (!(motion is VirtualBlendTree original)) return identity;
                var copy = VirtualBlendTree.Create("Floor frame " + original.Name);
                cache[motion] = copy;
                copy.BlendType = original.BlendType; copy.BlendParameter = original.BlendParameter;
                copy.BlendParameterY = original.BlendParameterY; copy.MinThreshold = original.MinThreshold; copy.MaxThreshold = original.MaxThreshold;
                copy.UseAutomaticThresholds = original.UseAutomaticThresholds; copy.NormalizedBlendValues = original.NormalizedBlendValues;
                copy.Children = original.Children.Select(child => new VirtualBlendTree.VirtualChildMotion {
                    Motion = Project(child.Motion), TimeScale = child.TimeScale, Threshold = child.Threshold,
                    Position = child.Position, Mirror = child.Mirror, CycleOffset = child.CycleOffset, DirectBlendParameter = child.DirectBlendParameter
                }).ToImmutableList();
                return copy;
            }
            VirtualClip Rotation(VirtualClip input)
            {
                var src = input?.Settings;
                var clip = VirtualClip.Create(input == null ? "Floor identity" : frame.Name + " " + input.Name);
                // NDMF intentionally leaves the curve cache of immutable VRC proxy clips empty.
                // Read only the SDK reference rotation. The actual locomotion motion remains a proxy.
                var proxy = input != null && input.IsMarkerClip && input.Name.StartsWith("proxy_")
                    ? UnityEditor.AssetDatabase.LoadAssetAtPath<AnimationClip>("Packages/com.vrchat.avatars/Samples/AV3 Demo Assets/Animation/ProxyAnim/" + input.Name + ".anim") : null;
                var axes = "xyzw".Select(axis => proxy ? UnityEditor.AnimationUtility.GetEditorCurve(proxy,
                    UnityEditor.EditorCurveBinding.FloatCurve("", typeof(Animator), "RootQ." + axis)) : input?.GetFloatCurve("", typeof(Animator), "RootQ." + axis)).ToArray();
                float length = Mathf.Max(1f/60, src?.stopTime ?? 1, axes.Max(curve => curve != null && curve.length > 0 ? curve[curve.length-1].time : 0));
                var times = new SortedSet<float> { 0, length };
                foreach (var curve in axes.Where(x => x != null && x.length > 0))
                    foreach (var key in curve.keys) if (key.time > 0 && key.time < length) times.Add(key.time);
                var curves = new[] { new AnimationCurve(), new AnimationCurve(), new AnimationCurve(), new AnimationCurve() };
                var turn = Quaternion.Euler(0, -(src?.orientationOffsetY ?? 0), 0);
                Quaternion previous = Quaternion.identity;
                foreach (var t in times)
                {
                    var q = turn * new Quaternion(axes[0]?.Evaluate(t) ?? 0, axes[1]?.Evaluate(t) ?? 0, axes[2]?.Evaluate(t) ?? 0, axes[3]?.Evaluate(t) ?? 1).normalized;
                    if (src?.mirror == true) q = new Quaternion(q.x,-q.y,-q.z,q.w);
                    if (undo) q = Quaternion.Inverse(q);
                    if (Quaternion.Dot(previous, q) < 0) q = new Quaternion(-q.x,-q.y,-q.z,-q.w);
                    previous = q;
                    for (int i = 0; i < 4; i++) curves[i].AddKey(new Keyframe(t, q[i]));
                }
                for (int i = 0; i < 4; i++) clip.SetFloatCurve("", typeof(Animator), "RootQ." + "xyzw"[i], curves[i]);
                foreach (var key in new[] { "RootT.x", "RootT.y", "RootT.z", "Spine Front-Back" })
                    clip.SetFloatCurve("", typeof(Animator), key, AnimationCurve.Constant(0, length, 0));
                var cfg = clip.Settings; cfg.loopTime = src?.loopTime ?? true;
                cfg.loopBlendOrientation = cfg.loopBlendPositionY = cfg.loopBlendPositionXZ = true;
                cfg.keepOriginalOrientation = cfg.keepOriginalPositionY = cfg.keepOriginalPositionXZ = true; cfg.heightFromFeet = false;
                cfg.hasAdditiveReferencePose = input != null; clip.Settings = cfg;
                if (input != null) { clip.AdditiveReferencePoseClip = identity; clip.AdditiveReferencePoseTime = 0; }
                return clip;
            }
        }

        static void BodyLayer(VirtualAnimatorController c, IReadOnlyList<float> offsets)
        {
            var layer = Layer(c, "ShoeHeight Body"); layer.BlendingMode = AnimatorLayerBlendingMode.Additive;
            var machine = layer.StateMachine;
            VirtualClip Offset(string name, float y)
            {
                var clip = VirtualClip.Create(name);
                // Identical identity rotation and zero muscle in reference and targets: the only delta is RootT.y.
                // Unity's humanoid importer ignores a root-only additive motion without a muscle binding.
                foreach (var (key, value) in new[] { ("RootT.x", 0f), ("RootT.y", 1 + y), ("RootT.z", 0f),
                    ("RootQ.x", 0f), ("RootQ.y", 0f), ("RootQ.z", 0f), ("RootQ.w", 1f), ("Spine Front-Back", 0f) })
                    clip.SetFloatCurve("", typeof(Animator), key, AnimationCurve.Constant(0, 1, value));
                var s = clip.Settings; s.loopTime = s.loopBlendOrientation = s.loopBlendPositionY = s.loopBlendPositionXZ = true;
                s.keepOriginalOrientation = s.keepOriginalPositionY = s.keepOriginalPositionXZ = true; s.heightFromFeet = false;
                clip.Settings = s; return clip;
            }
            var reference = Offset("Neutral", 0);
            machine.AnyStateTransitions = offsets.Select((offset, i) =>
            {
                var clip = Offset("Rise " + i, offset);
                var settings = clip.Settings; settings.hasAdditiveReferencePose = true; clip.Settings = settings;
                clip.AdditiveReferencePoseClip = reference; clip.AdditiveReferencePoseTime = 0;
                var state = machine.AddState("Height " + i, clip); state.WriteDefaultValues = true;
                if (i == 0) machine.DefaultState = state;
                return When.To(state, Blend, Index(Level, i));
            }).ToImmutableList();
        }
    }
}
