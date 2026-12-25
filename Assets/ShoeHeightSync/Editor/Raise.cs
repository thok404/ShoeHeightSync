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

    /// <summary>
    /// A height slider like the one of a pose tool, but moved by the shoes. It needs no pose tool and works on the poses VRChat plays itself.
    /// What it raises is only what is seen: the body and the viewpoint. The player and their collider stay where they are.
    /// Three small layers at the end of the Base controller, the same for any number of shoes:
    /// <list type="bullet">
    /// <item>Body adds the height of the shoes to whatever is playing. It checks nothing.</item>
    /// <item>Stance follows the wearer to the ground and up again on the desktop, and out of a seat.</item>
    /// <item>View puts the viewpoint to the head of the body, once whenever somebody asks for it: a change of shoes, a new stance, or whoever has dropped it.</item>
    /// </list>
    /// To get along with any other tool, known or not, they only do what can be done in any order and any number of times:
    /// add a height, and enter pose space, which means "the viewpoint is at the head I see" no matter who says it.
    /// So never play a pose, never look at what another tool is doing, and never leave pose space, which would drop the viewpoint of another tool. (Taking back a move of our own is the exception.)
    /// The one thing we have to know is when another tool drops the viewpoint, and that we do not guess: see <see cref="Listen"/>.
    /// </summary>
    internal static class Raise
    {
        const string P = BuildPass.Param;
        public const string Level = P + "/Level", Align = P + "/Align", Count = P + "/Count"; // which height; a request to put the viewpoint to the head; how often that was done for this request
        const string Clock = P + "/Clock";
        public const int Done = 0, Now = 1, Later = 2;    // Align. Later: somebody else has just dropped the viewpoint, let them finish first
        const float Blend = .12f;                         // seconds for the body to get to its new height
        const float Step = .02f;                          // between two calls of pose space
        const int Calls = 10, DesktopCalls = 60;          // They have to outlast Blend, and on the desktop going from standing to lying (1 s). In VR be done before one has seen the new shoes and looks down
        const float Upstanding = .97f;                    // Upright. In VR the headset is taken for the head of the standing pose, so whoever stoops now would be too tall afterwards
        const float Down = .85f, Up = .87f, Lying = .41f, Kneeling = .43f; // Upright. Down is above the heights where VRChat (0.7) and pose tools (0.8) stop playing the standing pose
        const float Moving = .05f;                        // metres per second. The head sways and leans while walking
        const float Finishing = 1.2f;                     // seconds until a pose has blended out, a seat has let go of the viewpoint, or somebody who got up or came back is really standing
        const float Bent = .94f;                          // Upright. Whoever bends down that far meanwhile, to look at the new shoes maybe, spoils it
        const float Fallen = .9f;                         // Upright. If it is below this the moment the viewpoint is moved, that was not the head of a standing body. Nobody bends down that fast
        const int Early = 5;                              // calls, "the moment the viewpoint is moved"

        public static VRCAvatarParameterDriver Drive(bool localOnly, params VRC_AvatarParameterDriver.Parameter[] what)
        {
            var d = ScriptableObject.CreateInstance<VRCAvatarParameterDriver>();
            d.localOnly = localOnly; d.parameters = what.ToList(); return d;
        }
        public static VRC_AvatarParameterDriver.Parameter Set(string name, float value) =>
            new VRC_AvatarParameterDriver.Parameter { type = VRC_AvatarParameterDriver.ChangeType.Set, name = name, value = value };
        static VRC_AvatarParameterDriver.Parameter Add(string name, float value) =>
            new VRC_AvatarParameterDriver.Parameter { type = VRC_AvatarParameterDriver.ChangeType.Add, name = name, value = value };
        static VRCAnimatorTemporaryPoseSpace PoseSpace(bool enter)
        {
            var b = ScriptableObject.CreateInstance<VRCAnimatorTemporaryPoseSpace>();
            b.enterPoseSpace = enter; b.fixedDelay = true; b.delayTime = 0; return b;
        }
        static VRCAnimatorTrackingControl Hips(Tracking to)
        {
            var b = ScriptableObject.CreateInstance<VRCAnimatorTrackingControl>(); b.trackingHip = to; return b;
        }

        /// <param name="offsets">Metres to stand higher than in the main shoe, for every value of <see cref="Level"/>. The first one is 0.</param>
        /// <returns>What went wrong, or null.</returns>
        public static string Install(AnimatorServicesContext asc, VRCAvatarDescriptor avatar, Animator animator, IReadOnlyList<float> offsets)
        {
            if (!asc.ControllerContext.Controllers.TryGetValue(VRCAvatarDescriptor.AnimLayerType.Base, out var c) || c == null) return Ui.BaseError;
            foreach (var (name, type) in new[] { ("IsLocal", Type.Bool), ("VRMode", Type.Int), ("Upright", Type.Float), ("VelocityMagnitude", Type.Float), ("Seated", Type.Bool), ("AFK", Type.Bool), ("TrackingType", Type.Int),
                (Level, Type.Int), (Align, Type.Int), (Count, Type.Int), (Clock, Type.Float) }) c.Declare(name, type);
            if (c.Parameters[Level].type != Type.Int || c.Parameters[Align].type != Type.Int) return Ui.TypeError;
            Listen(asc);
            float unit = 1 / (animator.humanScale * animator.transform.lossyScale.y); // metres to RootT
            BodyLayer(c, offsets.Select(o => o * unit).ToList());
            StanceLayer(c);
            // With the viewpoint of a lower shoe the wearer is less upright than with that of the main one.
            ViewLayer(c, Upstanding + Mathf.Min(0, offsets.Min()) / avatar.ViewPosition.y);
            return null;
        }

        static VirtualLayer Layer(VirtualAnimatorController c, string name)
        {
            var layer = c.AddLayer(new LayerPriority(100000), "ShoeHeight " + name); layer.DefaultWeight = 1; return layer; // after everything that poses the body
        }

        /// <summary>A state that only waits and does things. It animates a parameter nobody reads, to have a length.</summary>
        static VirtualState State(VirtualStateMachine machine, string name, float seconds, params StateMachineBehaviour[] does)
        {
            var clip = VirtualClip.Create(name);
            clip.SetFloatCurve("", typeof(Animator), Clock, AnimationCurve.Constant(0, seconds, 0));
            var s = machine.AddState(name, clip); s.WriteDefaultValues = false; s.Behaviours = does.ToImmutableList(); return s;
        }

        static void BodyLayer(VirtualAnimatorController c, IReadOnlyList<float> heights)
        {
            var layer = Layer(c, "Body"); layer.BlendingMode = AnimatorLayerBlendingMode.Additive;
            VirtualClip Lift(string name, float y, VirtualClip reference)
            {
                var clip = VirtualClip.Create(name);
                // Unity ignores an additive root motion without at least one muscle. The same in both clips, so only the height is added.
                foreach (var (key, value) in new[] { ("RootT.x", 0f), ("RootT.y", 1 + y), ("RootT.z", 0f),
                    ("RootQ.x", 0f), ("RootQ.y", 0f), ("RootQ.z", 0f), ("RootQ.w", 1f), ("Spine Front-Back", 0f) })
                    clip.SetFloatCurve("", typeof(Animator), key, AnimationCurve.Constant(0, 1, value));
                var s = clip.Settings; s.loopTime = s.loopBlendOrientation = s.loopBlendPositionY = s.loopBlendPositionXZ = true;
                s.keepOriginalOrientation = s.keepOriginalPositionY = s.keepOriginalPositionXZ = true; s.heightFromFeet = false;
                s.hasAdditiveReferencePose = reference != null; clip.Settings = s;
                if (reference != null) { clip.AdditiveReferencePoseClip = reference; clip.AdditiveReferencePoseTime = 0; }
                return clip;
            }
            var neutral = Lift("Neutral", 0, null);
            layer.StateMachine.AnyStateTransitions = heights.Select((height, i) =>
            {
                var state = layer.StateMachine.AddState("Height " + i, Lift("Rise " + i, height, neutral)); state.WriteDefaultValues = true;
                state.Behaviours = ImmutableList.Create<StateMachineBehaviour>(Drive(true, Set(Align, Now)));
                if (i == 0) layer.StateMachine.DefaultState = state;
                return When.To(state, Blend, new AnimatorCondition { parameter = Level, mode = Mode.Equals, threshold = i });
            }).ToImmutableList();
        }

        /// <summary>
        /// Leaving pose space puts the viewpoint back to where it was uploaded, and pose tools do that at the end of a pose. The height of the shoes is lost with it.
        /// So wherever that happens, ask for it again. This is all we add to the layers of others: a message to ourselves that changes nothing for them.
        /// Seats do it too, but often with the controller that is built into VRChat. The Stance layer takes care of them.
        /// </summary>
        static void Listen(AnimatorServicesContext asc)
        {
            static bool Drops(IEnumerable<StateMachineBehaviour> all) => all.Any(b => b is VRCAnimatorTemporaryPoseSpace space && !space.enterPoseSpace);
            foreach (var c in asc.ControllerContext.Controllers.Where(c => c.Value != null && !Equals(c.Key, VRCAvatarDescriptor.AnimLayerType.Sitting)).Select(c => c.Value).ToList())
            {
                ImmutableList<StateMachineBehaviour> Heard(ImmutableList<StateMachineBehaviour> all) { c.Declare(Align, Type.Int); return all.Add(Drive(true, Set(Align, Later))); }
                foreach (var node in c.AllReachableNodes().ToList())
                    if (node is VirtualState state && Drops(state.Behaviours)) state.Behaviours = Heard(state.Behaviours);
                    else if (node is VirtualStateMachine machine && Drops(machine.Behaviours)) machine.Behaviours = Heard(machine.Behaviours);
                    else if (node is VirtualLayer layer && layer.SyncedLayerIndex >= 0 && layer.SyncedLayerBehaviourOverrides.Values.Any(Drops))
                        layer.SyncedLayerBehaviourOverrides = layer.SyncedLayerBehaviourOverrides.ToImmutableDictionary(o => o.Key, o => Drops(o.Value) ? Heard(o.Value) : o.Value);
            }
        }

        /// <summary>
        /// On the desktop the viewpoint has to be taken along to the ground and up again. In VR the headset does that, and nothing has to be done.
        /// A seat has a viewpoint of its own and drops it when one gets up.
        /// </summary>
        static void StanceLayer(VirtualAnimatorController c)
        {
            var machine = Layer(c, "Stance").StateMachine;
            VirtualState Stance(string name, int align) => State(machine, name, 1, Drive(true, Set(Align, align)));
            VirtualState standing = Stance("Standing", Now), crouching = Stance("Crouching", Now), prone = Stance("Prone", Now);
            VirtualState seated = State(machine, "Seated", 1), left = Stance("Out of the seat", Later);
            machine.DefaultState = standing;
            VirtualStateTransition Sit() => When.To(seated, 0, c.Is("Seated", true));
            foreach (var up in new[] { standing, left }) up.Transitions = ImmutableList.Create(Sit(), When.To(crouching, 0, c.Is("VRMode", false), c.Below("Upright", Down)));
            crouching.Transitions = ImmutableList.Create(Sit(), When.To(standing, 0, c.Above("Upright", Up)), When.To(prone, 0, c.Below("Upright", Lying)));
            prone.Transitions = ImmutableList.Create(Sit(), When.To(crouching, 0, c.Above("Upright", Kneeling)));
            seated.Transitions = ImmutableList.Create(When.To(left, 0, c.Is("Seated", false)));
        }

        /// <summary>
        /// For the wearer only. Does nothing at all until other shoes than the main one are worn, and in VR not after going back to it either.
        /// On the desktop every request is met at once. In VR the headset is taken for the head of whatever pose is playing, so it has to be the standing one, and the wearer has to stand upright.
        /// </summary>
        static void ViewLayer(VirtualAnimatorController c, float upright)
        {
            var machine = Layer(c, "View").StateMachine;
            VirtualState loading = State(machine, "Loading", 1.5f), quiet = State(machine, "As uploaded", 1), idle = State(machine, "Aligned", 1);
            VirtualState low = State(machine, "Not now", 1), wait = State(machine, "Let them finish", Finishing, Drive(true, Set(Align, Now)));
            // As the height slider of pose tools does it: the hips go by the animation meanwhile, or the body would hang from the old viewpoint and never rise.
            VirtualState start = State(machine, "Follow", Step, PoseSpace(true), Hips(Tracking.Animation), Drive(true, Set(Align, Done), Set(Count, 0)));
            VirtualState a = State(machine, "Follow A", Step, PoseSpace(true), Drive(true, Add(Count, 1))), b = State(machine, "Follow B", Step, PoseSpace(true), Drive(true, Add(Count, 1)));
            VirtualState arrived = State(machine, "Arrived", Step, PoseSpace(true), Hips(Tracking.Tracking));
            // The head was swaying, so once more after stopping.
            VirtualState walking = State(machine, "Arrived walking", 1, PoseSpace(true), Hips(Tracking.Tracking)), again = State(machine, "Once more", Step, Drive(true, Set(Align, Now)));
            // The wearer is not upright any more. Take the viewpoint back, and once they are, try again.
            // But if it was the moment the viewpoint was moved, that was the head of an emote or of a low pose, and would be again. If a tool even ends its pose because of this, forget that as well, or the two would go on forever.
            VirtualState back = State(machine, "Taken back", Finishing, PoseSpace(false), Hips(Tracking.Tracking)), forget = State(machine, "Forget it", Step, Drive(true, Set(Align, Done)));
            machine.DefaultState = loading;

            AnimatorCondition Asked(int align) => new AnimatorCondition { parameter = Align, mode = Mode.Equals, threshold = align };
            AnimatorCondition vr = c.Is("VRMode", true), desktop = c.Is("VRMode", false), free = c.Is("Seated", false), main = c.Is(Level, false), other = c.Is(Level, true);
            AnimatorCondition still = c.Below("VelocityMagnitude", Moving), moving = c.Above("VelocityMagnitude", Moving), up = c.Above("Upright", upright);
            AnimatorCondition few = c.Below("TrackingType", 3.5f), many = c.Above("TrackingType", 3.5f); // points. VRChat has no pose space with full-body trackers, and the skeleton is scaled then
            AnimatorCondition away = c.Is("AFK", true), present = c.Is("AFK", false); // VRChat plays a pose of its own. The menu of SteamVR counts, too, and that is where one sets the height
            loading.Transitions = ImmutableList.Create(When.After(quiet, 1));
            quiet.Transitions = ImmutableList.Create(When.To(idle, 0, c.Is("IsLocal", true), other), When.To(forget, 0, Asked(Later)));
            idle.Transitions = ImmutableList.Create(
                When.To(low, 0, c.Is(Align, true), away),
                When.To(low, 0, vr, c.Is(Align, true), c.Below("Upright", Down)),
                When.To(low, 0, vr, c.Is(Align, true), many),
                When.To(wait, 0, vr, Asked(Later), free),
                When.To(start, 0, vr, Asked(Now), free, still, up),
                When.To(start, 0, desktop, c.Is(Align, true), free));
            low.Transitions = ImmutableList.Create(When.To(wait, 0, vr, few, up, present), When.To(wait, 0, desktop, present));
            wait.Transitions = ImmutableList.Create(When.After(idle, 1));
            VirtualStateTransition Fell() => When.To(back, 0, vr, c.Below("Upright", Fallen), c.Below(Count, Early));
            start.Transitions = ImmutableList.Create(Fell(), When.After(a, 1));
            foreach (var (here, next) in new[] { (a, b), (b, a) })
                here.Transitions = new[] { (vr, Calls), (desktop, DesktopCalls) }.SelectMany(m => new[] { When.To(arrived, 0, m.Item1, c.Above(Count, m.Item2 - 1), still), When.To(walking, 0, m.Item1, c.Above(Count, m.Item2 - 1), moving) })
                    .Prepend(When.To(back, 0, vr, c.Below("Upright", Bent), c.Above(Count, Early - 1))).Prepend(Fell()).Append(When.After(next, 1)).ToImmutableList();
            arrived.Transitions = ImmutableList.Create(When.To(quiet, 0, vr, main), When.After(idle, 1)); // in VR the main shoe needs nothing from here on
            walking.Transitions = ImmutableList.Create(When.To(idle, 0, c.Is(Align, true)), When.To(again, 0, still));
            again.Transitions = ImmutableList.Create(When.After(idle, 1));
            back.Transitions = ImmutableList.Create(When.To(again, 0, c.Above(Count, Early - 1)), When.After(forget, 1));
            forget.Transitions = ImmutableList.Create(When.To(quiet, 0, main), When.After(idle, 1));
        }
    }
}
