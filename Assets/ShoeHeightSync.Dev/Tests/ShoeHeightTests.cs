using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.modular_avatar.core;
using nadena.dev.ndmf;
using NUnit.Framework;
using ShoeHeightSync.Dev;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.TestTools;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDKBase;
using Kind = VRC.SDK3.Avatars.Components.VRCAvatarDescriptor.AnimLayerType;
using Object = UnityEngine.Object;

namespace ShoeHeightSync.Tests
{
    public class ShoeHeightTests
    {
        GameObject go; VRCAvatarDescriptor avatar;

        [SetUp] public void Before() { go = Mannequin.Create(false); avatar = go.GetComponent<VRCAvatarDescriptor>(); }
        [TearDown] public void After() { if (go) Object.DestroyImmediate(go); AvatarProcessor.CleanTemporaryAssets(); }

        ShoeHeightConfig Scanned()
        {
            var cfg = Setup.Create(avatar);
            Rescan(cfg);
            return cfg;
        }

        Dictionary<ShoeHeightConfig.Shoe, string> Rescan(ShoeHeightConfig cfg) { using (var feet = new Footwear(avatar)) return Setup.Rescan(cfg, feet); }
        List<string> Differences(ShoeHeightConfig cfg) { using (var feet = new Footwear(avatar)) return Setup.Differences(cfg, feet); }
        static ShoeHeightConfig.Shoe Shoe(ShoeHeightConfig cfg, string name) => cfg.shoes.Single(s => s.mesh && s.mesh.name == name);
        static float Depth(string shoe) => Mannequin.Outfits.Single(o => o.shoe == shoe).mm;

        /// <summary>Builds the avatar in place, the way an upload does it, and returns what the tool reported.</summary>
        List<string> Build()
        {
            LogAssert.ignoreFailingMessages = true; // this runs every NDMF plugin in the project, and others may log errors about such a bare avatar
            return ErrorReport.CaptureErrors(() => AvatarProcessor.ProcessAvatar(go)).Select(e => e.TheError).OfType<SimpleError>()
                .Select(e => e.TitleKey).Where(t => t.StartsWith(Setup.Name + Ui.Colon)).ToList();
        }

        AnimatorController Controller(Kind kind) => avatar.baseAnimationLayers.Concat(avatar.specialAnimationLayers).First(l => l.type == kind).animatorController as AnimatorController;
        static AnimatorControllerLayer Layer(AnimatorController c, string name) => c ? c.layers.FirstOrDefault(l => l.name == name) : null;

        // ---- measuring ----

        [Test] public void Scan_measures_every_sole()
        {
            var cfg = Scanned();
            Assert.That(cfg.shoes.Count, Is.EqualTo(3), "only the three shoes are found, not the body");
            foreach (var s in cfg.shoes) Assert.That(s.measuredMm, Is.EqualTo(Depth(s.mesh.name)).Within(0.11f), s.mesh.name);
            Assert.That(Differences(cfg), Is.Empty);
        }

        [Test] public void Socks_do_not_become_shoes_and_explicit_mesh_choices_survive_rescan()
        {
            var cfg = Scanned();
            var boots = Shoe(cfg, "Boots");
            var socks = new List<ShoeHeightConfig.Shoe>();
            foreach (var name in new[] { "Knee_Socks", "04taitu", "CC_Stocking", "靴下", "连裤袜" })
            {
                // Same bones, geometry and mesh asset as the boots, but a legwear object.
                var copy = Object.Instantiate(boots.mesh.gameObject, boots.mesh.transform.parent);
                copy.name = name;
                socks.Add(new ShoeHeightConfig.Shoe { mesh = copy.GetComponent<Renderer>() });
            }
            Assert.That(Differences(cfg), Is.Empty);
            Rescan(cfg);
            Assert.That(cfg.shoes.Count, Is.EqualTo(3));

            cfg.shoes.AddRange(socks);
            socks[1].addedByHand = true;
            socks[2].trimMm = 1;
            socks[3].manual = true;
            socks[4].trigger = boots.Trigger;
            Rescan(cfg);
            Rescan(cfg);
            Assert.That(cfg.shoes.Contains(socks[0]), Is.False);
            foreach (var s in socks.Skip(1)) Assert.That(cfg.shoes.Contains(s), Is.True);
            Assert.That(socks[0].mesh != null, "only the row should be removed");
            Assert.That(cfg.main.name, Is.EqualTo("Sneakers"));
        }

        [Test] public void A_shoe_that_is_not_drawn_does_not_become_the_main_one()
        {
            var heels = Mannequin.Outfits.Single(o => o.mm == 60).shoe;
            var mesh = go.GetComponentsInChildren<Renderer>(true).Single(r => r.name == heels);
            for (var t = mesh.transform; t != go.transform; t = t.parent) t.gameObject.SetActive(true);
            mesh.enabled = false;
            Assert.That(Scanned().main.name, Is.EqualTo("Sneakers"));
        }

        [Test] public void Preview_checks_geometry_even_when_a_saved_height_would_report_a_perfect_fit()
        {
            var cfg = Scanned();
            var boots = Shoe(cfg, "Boots");
            boots.measuredMm = 3.5f;
            using (var feet = new Footwear(avatar))
            using (var preview = new Preview(feet))
            {
                var sole = preview.VisibleSole(boots);
                Assert.That(sole * 1000, Is.EqualTo(-Depth("Boots")).Within(0.11f));
                var wrong = Preview.Fit.For(feet, boots.Drop);
                Assert.That(wrong.Y(sole) * 1000, Is.EqualTo(3.5f - Depth("Boots")).Within(0.11f));
                var correct = Preview.Fit.For(feet, Depth("Boots") * 0.001f);
                Assert.That(correct.Y(sole), Is.EqualTo(0).Within(0.00011f));
                Assert.That(boots.measuredMm, Is.EqualTo(3.5f));
            }
        }

        [Test] public void Measuring_ignores_where_the_avatar_stands_and_how_it_is_turned()
        {
            go.transform.SetPositionAndRotation(new Vector3(3, 2, -5), Quaternion.Euler(0, 77, 0));
            foreach (var s in Scanned().shoes) Assert.That(s.measuredMm, Is.EqualTo(Depth(s.mesh.name)).Within(0.11f), s.mesh.name);
        }

        [Test] public void Main_shoe_is_the_one_worn_by_default() => Assert.That(Scanned().main.name, Is.EqualTo("Sneakers"));

        [Test] public void Scanning_changes_nothing_but_the_added_child()
        {
            var before = go.GetComponentsInChildren<Transform>(true).ToDictionary(t => t, t => (t.gameObject.activeSelf, t.localPosition, t.localRotation, t.localScale));
            var view = avatar.ViewPosition;
            var cfg = Scanned();
            var added = go.GetComponentsInChildren<Transform>(true).Where(t => !before.ContainsKey(t)).ToList();
            Assert.That(added.All(t => t.IsChildOf(cfg.transform)));
            foreach (var kv in before) Assert.That((kv.Key.gameObject.activeSelf, kv.Key.localPosition, kv.Key.localRotation, kv.Key.localScale), Is.EqualTo(kv.Value), kv.Key.name);
            Assert.That(avatar.ViewPosition, Is.EqualTo(view));
        }

        [Test] public void Rescan_keeps_what_the_user_chose()
        {
            var cfg = Scanned();
            var boots = Shoe(cfg, "Boots"); boots.manual = true; boots.manualMm = 31; boots.trimMm = 1;
            Shoe(cfg, "PlatformHeels").use = false; Shoe(cfg, "Sneakers").measuredMm = 3;
            var added = Object.Instantiate(boots.mesh.gameObject, boots.mesh.transform.parent); added.name = "NewBoots";
            Assert.That(Differences(cfg).Count, Is.EqualTo(2), "the changed and the new shoe");
            Rescan(cfg);
            Assert.That(boots.Drop, Is.EqualTo(0.032f).Within(1e-5f));
            Assert.That(Shoe(cfg, "PlatformHeels").use, Is.False);
            Assert.That(Shoe(cfg, "Sneakers").measuredMm, Is.EqualTo(10).Within(0.11f));
            Assert.That(Shoe(cfg, "NewBoots").use);
            Object.DestroyImmediate(added);
            var notes = Rescan(cfg);
            Assert.That(cfg.shoes.Count, Is.EqualTo(4), "a removed shoe is flagged, not dropped");
            Assert.That(notes[cfg.shoes.Last()], Is.EqualTo(Ui.Gone));
        }

        [Test] public void Rename_is_opt_in_and_preserves_the_game_menu_label()
        {
            var cfg = Scanned();
            var toggle = cfg.menuItem.GetComponent<ModularAvatarMenuItem>();
            Assert.That(cfg.name, Is.EqualTo("ShoeHeightSync"));
            Assert.That(toggle.name, Is.EqualTo(cfg.name));
            cfg.name = toggle.name = "鞋底高度同步";
            toggle.label = "";
            Rescan(cfg);
            Assert.That(Setup.HasLegacyNames(cfg), Is.True);
            Setup.RenameLegacy(cfg);
            Assert.That(toggle.label, Is.EqualTo("鞋底高度同步"));
            Assert.That(Setup.HasLegacyNames(cfg), Is.False);
            cfg.name = "My shoes"; toggle.name = "鞋底高度同步"; toggle.label = "My switch";
            Setup.RenameLegacy(cfg);
            Assert.That(cfg.name, Is.EqualTo("My shoes"));
            Assert.That(toggle.label, Is.EqualTo("My switch"));
            Assert.That(toggle.name, Is.EqualTo(Setup.Name));
        }

        // ---- building ----

        [Test] public void Build_raises_the_view_ball_by_the_main_shoe()
        {
            Scanned();
            Assert.That(Build(), Is.Empty);
            Assert.That(avatar.ViewPosition.y, Is.EqualTo(Mannequin.ViewHeight + 0.010f).Within(1e-4f));
            Assert.That(go.GetComponentsInChildren<ShoeHeightConfig>(true), Is.Empty, "the settings do not get uploaded");
        }

        [Test] public void Only_the_switch_is_synced()
        {
            Scanned(); Build();
            var ours = avatar.expressionParameters.parameters.Where(p => p.name.StartsWith(BuildPass.Param)).ToDictionary(p => p.name, p => p.networkSynced);
            Assert.That(ours, Is.EquivalentTo(new Dictionary<string, bool> { { BuildPass.Param, true }, { Raise.Level, false }, { Raise.Busy, false }, { Raise.Held, false }, { Raise.Applied, false } }));
        }

        [Test] public void Every_level_moves_the_body_by_exactly_its_offset()
        {
            Scanned(); Build();
            using (var play = new Player(go, Controller(Kind.Base)))
            {
                float normal = play.Hips(0);
                Assert.That(new[] { 1, 2, 3 }.Select(i => (play.Hips(i) - normal) * 1000), Is.EqualTo(new[] { 50f, 15f, -10f }).Within(0.3f), "tallest first, bare feet last");
                Assert.That(play.Hips(0), Is.EqualTo(normal).Within(1e-4f));
            }
        }

        [Test] public void Changing_height_does_not_change_the_pose()
        {
            Scanned(); Build();
            var bones = Enumerable.Range(0, (int)HumanBodyBones.LastBone).Select(b => go.GetComponent<Animator>().GetBoneTransform((HumanBodyBones)b)).Where(b => b).ToList();
            using (var play = new Player(go, Controller(Kind.Base)))
                foreach (float upright in new[] { 1f, 0.5f, 0.2f }) // standing, crouching, prone
                {
                    play.animator.SetFloat("Upright", upright);
                    for (int i = 0; i < 3; i++) play.Hips(0);
                    var before = bones.Select(b => b.localRotation).ToList();
                    foreach (int level in new[] { 1, 2, 3 })
                    {
                        play.Hips(level);
                        Assert.That(bones.Select((b, i) => Quaternion.Angle(b.localRotation, before[i])).Max(), Is.LessThan(0.2f), $"upright {upright}, level {level}");
                    }
                }
        }

        [Test] public void Only_desktop_can_release_an_owned_view_on_a_stance_change()
        {
            Scanned(); Build();
            var controller = Controller(Kind.Base);
            var view = Layer(controller, "ShoeHeight View").stateMachine;
            Assert.That(view.anyStateTransitions, Has.Length.EqualTo(3));
            foreach (var exit in view.anyStateTransitions)
            {
                Assert.That(exit.conditions.Any(c => c.parameter == "VRMode" && c.mode == AnimatorConditionMode.Equals && c.threshold == 0), Is.True);
                Assert.That(exit.conditions.Any(c => c.parameter == BuildPass.Param + "/ViewOwned" && c.mode == AnimatorConditionMode.If), Is.True);
                Assert.That(exit.conditions.Any(c => c.parameter == Raise.Busy && c.mode == AnimatorConditionMode.IfNot), Is.True);
                Assert.That(exit.destinationState.behaviours.OfType<VRCAnimatorTemporaryPoseSpace>().Single().enterPoseSpace, Is.False);
            }
        }

        [Test] public void In_VR_the_view_moves_only_while_standing_upright_and_still()
        {
            Scanned(); Build();
            var controller = Controller(Kind.Base);
            var view = Layer(controller, "ShoeHeight View").stateMachine;
            var starts = view.states.Single(s => s.state.name == "Watch height").state.transitions.Where(t => t.destinationState.name.StartsWith("Follow ")).ToList();
            Assert.That(starts, Has.Count.EqualTo(3 * 4 * 2), "every shoe but the main one, from every other height, with the hips free or held by another tool");
            foreach (var t in starts)
            {
                Assert.That(t.conditions.Any(c => c.parameter == "VRMode" && c.mode == AnimatorConditionMode.NotEqual), Is.True);
                Assert.That(t.conditions.Any(c => c.parameter == BuildPass.Param + "/Still" && c.mode == AnimatorConditionMode.Greater), Is.True);
            }
            using (var play = new Player(go, controller))
            {
                bool Still(int frames = 40) { play.Run(frames); return play.animator.GetFloat(BuildPass.Param + "/Still") > 0.5f; }
                Assert.That(Still(), Is.True);
                foreach (var (name, away, back) in new[] { ("Upright", 0.88f, 1f), ("Upright", 0.5f, 1f), ("VelocityMagnitude", 2f, 0f), ("Grounded", 0f, 1f), ("Seated", 1f, 0f) })
                {
                    play.Set(name, away); Assert.That(Still(3), Is.False, $"{name} {away}");
                    play.Set(name, back); Assert.That(Still(5), Is.False, $"{name} {back}, too early");
                    Assert.That(Still(80), Is.True, $"{name} {back}");
                }
            }
        }

        // Levels: 0 the main shoe, 1 +50 mm, 2 +15 mm, 3 -10 mm, 255 somewhere on the way.
        [TestCase(1f), TestCase(0.5f)] public void In_VR_the_wearer_may_be_bent_by_no_more_than_what_the_shoes_are_worth(float size)
        {
            go.transform.localScale = Vector3.one * size; avatar.ViewPosition *= size; // the way everybody scales an avatar
            Scanned(); Build();
            var watch = Layer(Controller(Kind.Base), "ShoeHeight View").stateMachine.states.Single(s => s.state.name == "Watch height").state;
            List<AnimatorStateTransition> Ways(string to, int from) => watch.transitions.Where(t => t.destinationState.name == to && t.conditions.Any(c => c.parameter == Raise.Applied && c.mode == AnimatorConditionMode.Equals && c.threshold == from)).ToList();
            foreach (var (from, to, mm) in new[] { (0, 1, 50), (2, 1, 35), (3, 1, 50), (255, 1, 50), (0, 2, 15), (1, 2, 15), (0, 3, 10), (1, 3, 10), (255, 3, 10) })
                foreach (var name in new[] { $"Follow {to}", $"Follow {to} held" })
                    Assert.That(Ways(name, from).Single().conditions.Single(c => c.parameter == "Upright").threshold, Is.EqualTo(1 - mm / 1000f / Mannequin.ViewHeight).Within(3e-4f), $"{from} to {to}");
            // Too low for that, the viewpoint goes back to where it was uploaded, if that is nearer than where it is.
            foreach (var (from, to, count) in new[] { (0, 1, 0), (2, 1, 0), (3, 1, 2), (1, 2, 2), (1, 3, 2), (2, 3, 2), (0, 3, 0), (255, 1, 1) })
                Assert.That(Ways($"Let go {to}", from), Has.Count.EqualTo(count), $"{from} to {to}");
            foreach (var t in watch.transitions.Where(t => t.destinationState.name.StartsWith("Let go ")))
                Assert.That(t.conditions.Any(c => c.parameter == "VRMode" && c.mode == AnimatorConditionMode.NotEqual), Is.True);
        }

        [Test] public void Leaving_a_seat_tells_that_the_viewpoint_is_back_where_it_was()
        {
            Scanned(); Build();
            var leaving = Controller(Kind.Sitting).layers.SelectMany(l => l.stateMachine.states).Select(s => s.state)
                .Where(s => s.behaviours.OfType<VRCAnimatorTemporaryPoseSpace>().Any(b => !b.enterPoseSpace)).ToList();
            Assert.That(leaving, Is.Not.Empty);
            foreach (var s in leaving)
                Assert.That(s.behaviours.OfType<VRCAvatarParameterDriver>().SelectMany(b => b.parameters).Where(p => p.name == Raise.Applied || p.name == Raise.Busy).Select(p => (p.name, p.value)),
                    Is.EquivalentTo(new[] { (Raise.Busy, 0f), (Raise.Applied, 0f) }), s.name);
        }

        [Test] public void On_the_desktop_the_view_waits_for_the_end_of_walking_and_of_other_poses()
        {
            Scanned(); Build();
            var controller = Controller(Kind.Base);
            var watch = Layer(controller, "ShoeHeight View").stateMachine.states.Single(s => s.state.name == "Watch height").state;
            foreach (var name in new[] { "Settle 1", "Settle 2", "Settle 3" })
            {
                var to = watch.transitions.Single(t => t.destinationState.name == name);
                Assert.That(to.conditions.Any(c => c.parameter == BuildPass.Param + "/Calm" && c.mode == AnimatorConditionMode.Greater), Is.True, name);
                Assert.That(to.destinationState.transitions.Any(t => t.destinationState == watch && t.conditions.Any(c => c.parameter == BuildPass.Param + "/Calm" && c.mode == AnimatorConditionMode.Less)), Is.True, name);
            }
            using (var play = new Player(go, controller))
            {
                bool Calm(int frames) { play.Run(frames); return play.animator.GetFloat(BuildPass.Param + "/Calm") > 0.5f; }
                Assert.That(Calm(80), Is.True);
                play.Set("Upright", 0.3f); Assert.That(Calm(3), Is.True, "crouching with C is followed on the desktop");
                play.Set("VelocityMagnitude", 2); Assert.That(Calm(3), Is.False);
                play.Set("VelocityMagnitude", 0); Assert.That(Calm(5), Is.False); Assert.That(Calm(80), Is.True);
            }
        }

        [Test] public void The_hips_are_given_back_to_tracking()
        {
            Scanned(); Build();
            var ours = Controller(Kind.Base).layers.Where(l => l.name.StartsWith("ShoeHeight ")).SelectMany(l => l.stateMachine.states).Select(s => s.state).ToList();
            VRCAnimatorTrackingControl Of(AnimatorState s) => s.behaviours.OfType<VRCAnimatorTrackingControl>().SingleOrDefault();
            foreach (var s in ours.Where(s => Of(s)))
            {
                var b = Of(s);
                Assert.That(new[] { b.trackingHead, b.trackingLeftHand, b.trackingRightHand, b.trackingLeftFoot, b.trackingRightFoot, b.trackingEyes, b.trackingMouth, b.trackingLeftFingers, b.trackingRightFingers },
                    Is.All.EqualTo(VRC_AnimatorTrackingControl.TrackingType.NoChange), s.name);
            }
            var taking = ours.Where(s => Of(s) && Of(s).trackingHip == VRC_AnimatorTrackingControl.TrackingType.Animation).ToList();
            Assert.That(taking.Select(s => s.name), Is.EquivalentTo(new[] { "Follow 1", "Follow 2", "Follow 3" }));
            // Every way on from there leads to a state that gives them back, or is open only while another tool has them.
            foreach (var start in taking)
            {
                var seen = new HashSet<AnimatorState>(); var next = new Queue<AnimatorState>(new[] { start });
                while (next.Count > 0)
                    foreach (var way in next.Dequeue().transitions)
                    {
                        var to = way.destinationState;
                        if (way.conditions.Any(c => c.parameter == Raise.Held && c.mode == AnimatorConditionMode.If) || Of(to) && Of(to).trackingHip == VRC_AnimatorTrackingControl.TrackingType.Tracking) continue;
                        Assert.That(to.name, Does.StartWith("Follow "), start.name);
                        if (seen.Add(to)) next.Enqueue(to);
                    }
            }
        }

        [Test] public void Hips_held_by_another_tool_are_noted_and_left_alone()
        {
            var tool = new AnimatorController(); tool.AddLayer("Anchor");
            foreach (var (name, to) in new[] { ("Free", VRC_AnimatorTrackingControl.TrackingType.Tracking), ("Anchored", VRC_AnimatorTrackingControl.TrackingType.Animation) })
            {
                var control = ScriptableObject.CreateInstance<VRCAnimatorTrackingControl>(); control.trackingHip = to;
                var state = tool.layers[0].stateMachine.AddState(name); state.motion = new AnimationClip(); state.behaviours = new StateMachineBehaviour[] { control };
            }
            // The same once more from a layer that is synced to the first.
            var over = ScriptableObject.CreateInstance<VRCAnimatorTrackingControl>(); over.trackingHip = VRC_AnimatorTrackingControl.TrackingType.Animation;
            var synced = new AnimatorControllerLayer { name = "Synced", syncedLayerIndex = 0, defaultWeight = 1, stateMachine = new AnimatorStateMachine() };
            synced.SetOverrideBehaviours(tool.layers[0].stateMachine.states.Single(s => s.state.name == "Free").state, new StateMachineBehaviour[] { over });
            tool.AddLayer(synced);
            var merge = new GameObject("Tool"); merge.transform.SetParent(go.transform, false);
            var m = merge.AddComponent<ModularAvatarMergeAnimator>(); m.animator = tool; m.layerType = Kind.Base; m.pathMode = MergeAnimatorPathMode.Absolute;
            Scanned(); Build();
            var states = Controller(Kind.Base).layers.SelectMany(l => l.stateMachine.states).Select(s => s.state).ToList();
            float Notes(string state) => states.Single(s => s.name == state).behaviours.OfType<VRCAvatarParameterDriver>().SelectMany(b => b.parameters).Single(p => p.name == Raise.Held).value;
            Assert.That(Notes("Anchored"), Is.EqualTo(1));
            Assert.That(Notes("Free"), Is.EqualTo(0));
            Assert.That(Layer(Controller(Kind.Base), "Synced").GetOverrideBehaviours(states.Single(s => s.name == "Free")).OfType<VRCAvatarParameterDriver>().SelectMany(b => b.parameters).Single(p => p.name == Raise.Held).value, Is.EqualTo(1));
            foreach (var s in states.Where(s => s.name == "Release view" || s.name.EndsWith(" held")))
                Assert.That(s.behaviours.OfType<VRCAnimatorTrackingControl>(), Is.Empty, s.name);
        }

        [Test] public void Low_poses_of_other_tools_are_told_from_standing_ones()
        {
            var tool = new AnimatorController(); tool.AddLayer("Poses");
            AnimationClip Pose(string name, float y) { var clip = new AnimationClip { name = name }; foreach (var (k, v) in new[] { ("RootT.y", y), ("RootQ.w", 1f), ("Spine Front-Back", 0f) }) clip.SetCurve("", typeof(Animator), k, AnimationCurve.Constant(0, 1, v)); return clip; }
            var machine = tool.layers[0].stateMachine;
            machine.AddState("Off").motion = new AnimationClip();
            machine.AddState("Idle").motion = Pose("Idle", 0.95f);
            machine.AddState("Chair").motion = Pose("Chair", 0.64f);
            var lift = new BlendTree { name = "Height", blendParameter = "Lift" }; lift.AddChild(Pose("Floor", 0.3f)); lift.AddChild(Pose("Floor lifted", 3.3f));
            tool.AddParameter("Lift", UnityEngine.AnimatorControllerParameterType.Float);
            machine.AddState("Floor").motion = lift;
            var merge = new GameObject("Tool"); merge.transform.SetParent(go.transform, false);
            var m = merge.AddComponent<ModularAvatarMergeAnimator>(); m.animator = tool; m.layerType = Kind.Base; m.pathMode = MergeAnimatorPathMode.Absolute;
            Scanned(); Build();
            var states = Controller(Kind.Base).layers.SelectMany(l => l.stateMachine.states).Select(s => s.state).ToList();
            float Posed(string state) => states.Single(s => s.name == state).behaviours.OfType<VRCAvatarParameterDriver>().SelectMany(b => b.parameters).Single(p => p.name == BuildPass.Param + "/Posed1").value;
            Assert.That(new[] { "Off", "Idle", "Chair", "Floor" }.Select(Posed), Is.EqualTo(new[] { 0f, 0f, 1f, 1f }));
        }

        [Test] public void Desktop_sampling_requires_a_settled_pose_and_a_second_evaluation()
        {
            Scanned(); Build();
            var controller = Controller(Kind.Base);
            var weights = Layer(controller, "ShoeHeight Desktop weights");
            Assert.That(weights.syncedLayerIndex, Is.GreaterThanOrEqualTo(0));
            var view = Layer(controller, "ShoeHeight View").stateMachine;
            var candidates = view.states.Select(s => s.state).Where(s => s.name.StartsWith("Desktop stable ")).ToArray();
            Assert.That(candidates, Has.Length.EqualTo(9), "three nonzero levels × three poses");
            foreach (var candidate in candidates)
            {
                Assert.That(candidate.behaviours.OfType<VRCAnimatorTemporaryPoseSpace>(), Is.Empty);
                var enter = candidate.transitions.Single(t => t.destinationState.behaviours.OfType<VRCAnimatorTemporaryPoseSpace>().Any(b => b.enterPoseSpace));
                Assert.That(enter.conditions.Any(c => c.parameter.StartsWith(BuildPass.Param + "/Desktop/") && c.mode == AnimatorConditionMode.Greater && c.threshold >= .999f), Is.True);
                Assert.That(enter.conditions.Any(c => c.parameter == "Upright"), Is.True);
                Assert.That(enter.conditions.Any(c => c.parameter == Raise.Level), Is.True);
            }
        }

        [Test] public void Bare_feet_count_only_after_a_moment_without_shoes()
        {
            Scanned(); Build();
            var fx = Controller(Kind.FX);
            using (var play = new Player(go, fx))
            {
                int layer = Array.FindIndex(fx.layers, l => l.name == "ShoeHeight Apply");
                string At(params string[] names) => names.FirstOrDefault(n => play.animator.GetCurrentAnimatorStateInfo(layer).IsName(n)) ?? "?";
                string Wear(int outfit, int frames) { play.Set(Mannequin.Outfit, outfit); play.Run(frames); return At("Shoe 1", "Shoe 2", "No shoe", "As uploaded"); }
                play.Set("IsLocal", 1); play.Set(BuildPass.Param, 1); play.Set("TrackingType", 3);
                Assert.That(Wear(2, 60), Is.EqualTo("Shoe 1"));
                Assert.That(Wear(3, 6), Is.EqualTo("Shoe 1"), "0.12 s without shoes");
                Assert.That(Wear(1, 6), Is.EqualTo("Shoe 1"), "short-lived candidate");
                Assert.That(Wear(1, 10), Is.EqualTo("Shoe 2"));
                Assert.That(Wear(3, 40), Is.EqualTo("No shoe"));
                Assert.That(Wear(2, 6), Is.EqualTo("No shoe"));
                Assert.That(Wear(2, 10), Is.EqualTo("Shoe 1"));
            }
        }

        [Test] public void Pose_space_of_other_tools_is_watched()
        {
            var other = new AnimatorController(); other.AddLayer("Sleep tool"); other.AddParameter("Sleep", UnityEngine.AnimatorControllerParameterType.Bool);
            var machine = other.layers[0].stateMachine;
            foreach (var enter in new[] { false, true })
            {
                var pose = ScriptableObject.CreateInstance<VRCAnimatorTemporaryPoseSpace>();
                pose.enterPoseSpace = enter;
                machine.AddState(enter ? "Lie down" : "Get up").behaviours = new StateMachineBehaviour[] { pose };
            }
            for (int i = 0; i < avatar.baseAnimationLayers.Length; i++)
                if (avatar.baseAnimationLayers[i].type == Kind.FX) { avatar.baseAnimationLayers[i].isDefault = false; avatar.baseAnimationLayers[i].animatorController = other; }
            Scanned(); Build();
            var states = Controller(Kind.FX).layers.SelectMany(l => l.stateMachine.states).Select(s => s.state).ToList();
            string Sets(string state) => string.Join(",", states.Single(s => s.name == state).behaviours.OfType<VRCAvatarParameterDriver>().SelectMany(b => b.parameters).Select(p => p.name.Split('/')[1] + p.value));
            Assert.That(Sets("Lie down"), Is.EqualTo("Busy1"));
            Assert.That(Sets("Get up"), Is.EqualTo("Busy0"));
            bool Moves(string state) => states.Single(s => s.name == state).behaviours.OfType<VRCAnimatorTemporaryPoseSpace>().Any();
            Assert.That(Moves("Lie down"), Is.True);
            Assert.That(Moves("Get up"), Is.False, "clearing is left to the View layer, which keeps the viewpoint of the shoes if the tool had not moved it");
        }

        [Test] public void Without_a_main_shoe_the_view_ball_stays()
        {
            var cfg = Scanned(); cfg.main = null;
            Build();
            Assert.That(avatar.ViewPosition.y, Is.EqualTo(Mannequin.ViewHeight).Within(1e-4f));
            using (var play = new Player(go, Controller(Kind.Base))) Assert.That((play.Hips(1) - play.Hips(0)) * 1000, Is.EqualTo(60).Within(0.3f));
        }

        [Test] public void A_floor_adjuster_of_the_user_is_taken_into_account()
        {
            var floor = new GameObject("Floor"); floor.transform.SetParent(go.transform, false); floor.transform.localPosition = Vector3.down * 0.005f; floor.AddComponent<ModularAvatarFloorAdjuster>();
            Assert.That(Scanned().shoes.Single(s => s.mesh.name == "Sneakers").measuredMm, Is.EqualTo(5).Within(0.11f), "5 of the 10 mm are already made up");
            Build();
            Assert.That(avatar.ViewPosition.y, Is.EqualTo(Mannequin.ViewHeight + 0.010f).Within(1e-4f));
        }

        [Test] public void Legacy_scale_settings_use_lift_and_keep_full_body_compensation()
        {
            var cfg = Scanned();
            var snapshot = UnityEditor.EditorJsonUtility.ToJson(cfg);
            UnityEditor.EditorJsonUtility.FromJsonOverwrite("{\"method\":1,\"flatFeet\":true}", cfg);
            Assert.That(UnityEditor.EditorJsonUtility.ToJson(cfg), Is.EqualTo(snapshot));
            Build();
            Assert.That(Layer(Controller(Kind.Base), "ShoeHeight Body").blendingMode, Is.EqualTo(AnimatorLayerBlendingMode.Additive));
            Assert.That(Layer(Controller(Kind.FX), "ShoeHeight Feet"), Is.Null);
            Assert.That(go.GetComponentsInChildren<VRCScaleConstraint>(true).Length, Is.EqualTo(4), "original, two shoes and bare feet");
        }

        [Test] public void Another_scale_constraint_only_costs_the_full_body_part()
        {
            var size = new GameObject("BodySize"); size.transform.SetParent(go.transform, false);
            size.AddComponent<VRCScaleConstraint>().TargetTransform = go.transform.Find("Armature");
            Scanned();
            Assert.That(Build().Single(), Does.Contain(string.Format(Ui.ScaleError, Ui.ScaleConstraint)));
            Assert.That(Layer(Controller(Kind.Base), "ShoeHeight Body"), Is.Not.Null);
        }

        [Test] public void Two_settings_objects_are_refused()
        {
            Scanned(); Setup.Create(avatar).name = "second";
            Assert.That(Build(), Has.Some.Contains(Ui.Duplicate));
        }

        [Test] public void The_switch_may_be_renamed()
        {
            var p = Setup.Parameters(Scanned()); var x = p.parameters[0]; x.remapTo = "MyShoes"; p.parameters[0] = x;
            Build();
            var used = Layer(Controller(Kind.FX), "ShoeHeight Level").stateMachine.anyStateTransitions.SelectMany(t => t.conditions).Select(c => c.parameter).Distinct().ToList();
            Assert.That(used, Does.Contain("MyShoes").And.Not.Contain(BuildPass.Param));
        }

        /// <summary>Plays one controller on the built avatar. Parameter drivers do not run here; PlayProbe covers those.</summary>
        sealed class Player : IDisposable
        {
            public readonly Animator animator; readonly Transform hips;

            public Player(GameObject avatar, AnimatorController controller)
            {
                animator = avatar.GetComponent<Animator>(); animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                animator.runtimeAnimatorController = controller; animator.Rebind();
                animator.SetFloat("Upright", 1); animator.SetBool("Grounded", true);
                hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            }

            /// <summary>Other tools turn Bool and Int parameters into Float ones while building, so go by the type it has now.</summary>
            public void Set(string name, float value)
            {
                var type = animator.parameters.FirstOrDefault(p => p.name == name)?.type;
                if (type == UnityEngine.AnimatorControllerParameterType.Float) animator.SetFloat(name, value);
                else if (type == UnityEngine.AnimatorControllerParameterType.Int) animator.SetInteger(name, (int)value);
                else if (type != null) animator.SetBool(name, value > 0.5f);
            }

            public void Run(int frames = 25) { for (int i = 0; i < frames; i++) animator.Update(0.02f); }
            public float Hips(int level) { animator.SetInteger("ShoeHeightSync/Level", level); Run(); return hips.position.y; }
            public void Dispose() { if (animator) animator.runtimeAnimatorController = null; }
        }
    }
}
