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
            Assert.That(ours, Is.EquivalentTo(new Dictionary<string, bool> { { BuildPass.Param, true }, { Raise.Level, false }, { Raise.Align, false } }));
        }

        // ---- getting along with other tools ----

        List<AnimatorControllerLayer> Ours() => Controller(Kind.Base).layers.Where(l => l.name.StartsWith(Fingerprint.Ours)).ToList();
        static string Conditions(AnimatorStateTransition t) => string.Join(" ", t.conditions.Select(c => $"{c.parameter.Split('/').Last()}:{c.mode}:{c.threshold}"));
        static IEnumerable<AnimatorState> States(AnimatorControllerLayer layer) => layer.stateMachine.states.Select(s => s.state);
        static IEnumerable<AnimatorStateTransition> Ways(AnimatorControllerLayer layer) => layer.stateMachine.anyStateTransitions.Concat(States(layer).SelectMany(s => s.transitions));

        /// <summary>A tool that uses everything such tools use: pose space, tracking control, drivers, a height slider, sub state machines and a synced layer.</summary>
        void AddOtherTool(Kind kind, bool leavesPoseSpace)
        {
            var tool = new AnimatorController { name = "Other tool" };
            tool.AddParameter("Pose", UnityEngine.AnimatorControllerParameterType.Int); tool.AddParameter("Lift", UnityEngine.AnimatorControllerParameterType.Float); tool.AddParameter("Upright", UnityEngine.AnimatorControllerParameterType.Float);
            AnimationClip Clip(string name, float y) { var clip = new AnimationClip { name = name }; foreach (var (k, v) in new[] { ("RootT.y", y), ("RootQ.w", 1f), ("Spine Front-Back", 0f) }) clip.SetCurve("", typeof(Animator), k, AnimationCurve.Constant(0, 1, v)); return clip; }
            tool.AddLayer("Poses");
            var machine = tool.layers[0].stateMachine;
            AnimatorState none = machine.AddState("No pose"), pose = machine.AddStateMachine("Poses").AddState("Pose");
            none.motion = Clip("Empty", 1);
            var tree = new BlendTree { name = "Height", blendParameter = "Lift" }; tree.AddChild(Clip("Floor", 0.3f)); tree.AddChild(Clip("Floor lifted", 3.3f)); pose.motion = tree;
            none.AddTransition(pose).AddCondition(AnimatorConditionMode.NotEqual, 0, "Pose"); pose.AddTransition(none).AddCondition(AnimatorConditionMode.Equals, 0, "Pose"); machine.AddAnyStateTransition(none).AddCondition(AnimatorConditionMode.Greater, 0.8f, "Upright");
            var enter = ScriptableObject.CreateInstance<VRCAnimatorTemporaryPoseSpace>(); enter.enterPoseSpace = true;
            var leave = ScriptableObject.CreateInstance<VRCAnimatorTemporaryPoseSpace>(); leave.enterPoseSpace = !leavesPoseSpace;
            var hold = ScriptableObject.CreateInstance<VRCAnimatorTrackingControl>(); hold.trackingHip = hold.trackingLeftFoot = VRC_AnimatorTrackingControl.TrackingType.Animation;
            pose.behaviours = new StateMachineBehaviour[] { enter, hold, Raise.Drive(true, Raise.Set("Lift", 0.5f)) }; none.behaviours = new StateMachineBehaviour[] { leave };
            tool.AddLayer(new AnimatorControllerLayer { name = "Synced", syncedLayerIndex = 0, defaultWeight = 0.5f, stateMachine = new AnimatorStateMachine { name = "Synced" } });
            var merge = new GameObject("Tool " + kind); merge.transform.SetParent(go.transform, false);
            var m = merge.AddComponent<ModularAvatarMergeAnimator>(); m.animator = tool; m.layerType = kind; m.pathMode = MergeAnimatorPathMode.Absolute;
        }

        [Test] public void Everything_of_other_tools_is_built_as_without_this_one()
        {
            var kinds = new[] { Kind.Base, Kind.Additive, Kind.Gesture, Kind.Action, Kind.FX, Kind.Sitting };
            Dictionary<Kind, (string layers, Dictionary<string, string> parameters)> Built(bool withThisTool)
            {
                After(); Before();
                AddOtherTool(Kind.Base, true); AddOtherTool(Kind.FX, true);
                if (withThisTool) Scanned();
                Build();
                if (withThisTool) Assert.That(Ours(), Has.Count.EqualTo(3)); else Assert.That(Ours(), Is.Empty);
                return kinds.ToDictionary(k => k, k => Controller(k) ? (Fingerprint.Of(Controller(k)), Fingerprint.Parameters(Controller(k))) : ("default", new Dictionary<string, string>()));
            }
            var without = Built(false); var with = Built(true);
            Assert.That(without[Kind.Base].layers, Does.Contain("STATE Pose ").And.Contain("VRCAnimatorTemporaryPoseSpace").And.Contain("LAYER Synced"));
            foreach (var kind in kinds)
            {
                Assert.That(with[kind].layers, Is.EqualTo(without[kind].layers), kind.ToString());
                Assert.That(without[kind].parameters, Is.SubsetOf(with[kind].parameters), kind.ToString());
                Assert.That(with[kind].parameters.Keys.Except(without[kind].parameters.Keys), Is.SubsetOf(FromVRChat), "what VRChat itself says");
            }
        }

        [Test] public void Whoever_drops_the_viewpoint_tells_us_and_nobody_else_does()
        {
            var kinds = new[] { Kind.Base, Kind.Additive, Kind.Gesture, Kind.Action, Kind.FX };
            foreach (var kind in kinds) AddOtherTool(kind, kind != Kind.Gesture);
            AddOtherTool(Kind.Sitting, true);
            Scanned(); Build();
            foreach (var kind in kinds)
            {
                var telling = new List<string>();
                foreach (var layer in Controller(kind).layers.Where(l => !l.name.StartsWith(Fingerprint.Ours) && l.stateMachine))
                    foreach (var state in AllStates(layer.stateMachine).Where(s => s.behaviours.Any(Fingerprint.IsOurs)))
                    {
                        telling.Add(state.name);
                        var message = state.behaviours.OfType<VRCAvatarParameterDriver>().Single(Fingerprint.IsOurs);
                        Assert.That(state.behaviours.Last(), Is.SameAs(message));
                        Assert.That(message.parameters.Select(p => (p.name, p.type, p.value)), Is.EqualTo(new[] { (Raise.Align, VRC_AvatarParameterDriver.ChangeType.Set, (float)Raise.Later) }));
                    }
                Assert.That(telling, Is.EqualTo(kind == Kind.Gesture ? new string[0] : new[] { "No pose" }), kind.ToString());
                if (kind != Kind.Gesture) Assert.That(Controller(kind).parameters.Select(p => p.name), Does.Contain(Raise.Align));
            }
            Assert.That(AllStates(Controller(Kind.Sitting).layers.Last().stateMachine).SelectMany(s => s.behaviours).Where(Fingerprint.IsOurs), Is.Empty, "seats are noticed by the parameter of VRChat");
        }
        static IEnumerable<AnimatorState> AllStates(AnimatorStateMachine m) => m.states.Select(s => s.state).Concat(m.stateMachines.SelectMany(s => AllStates(s.stateMachine)));

        static readonly string[] FromVRChat = { "IsLocal", "VRMode", "Upright", "VelocityMagnitude", "Seated", "AFK", "TrackingType" };

        [Test] public void Our_layers_come_last_and_do_only_what_nobody_can_mind()
        {
            AddOtherTool(Kind.Base, true); Scanned(); Build();
            var layers = Controller(Kind.Base).layers;
            Assert.That(layers.Skip(layers.Length - 3).Select(l => l.name), Is.EqualTo(new[] { "ShoeHeight Body", "ShoeHeight Stance", "ShoeHeight View" }));
            var behaviours = Ours().SelectMany(States).SelectMany(s => s.behaviours).ToList();
            // Leaving pose space would drop the viewpoint of another tool. The only exception takes back a move of our own that went to the head of a low pose.
            var leaving = Ours().SelectMany(States).Where(s => s.behaviours.OfType<VRCAnimatorTemporaryPoseSpace>().Any(b => !b.enterPoseSpace)).ToList();
            Assert.That(leaving.Select(s => s.name), Is.EqualTo(new[] { "Taken back" }));
            var ways = Ours().SelectMany(l => States(l).SelectMany(s => s.transitions.Where(t => t.destinationState == leaving[0]).Select(t => (from: s.name, when: Conditions(t))))).ToList();
            Assert.That(ways.Select(w => w.from).Distinct(), Is.EqualTo(new[] { "Follow", "Follow A", "Follow B" }));
            Assert.That(ways.Select(w => w.when).Distinct(), Is.EqualTo(new[] { "VRMode:NotEqual:0 Upright:Less:0.9 Count:Less:5", "VRMode:NotEqual:0 Upright:Less:0.94 Count:Greater:4" }));
            foreach (var b in behaviours.OfType<VRCAnimatorTrackingControl>())
                Assert.That(new[] { b.trackingHead, b.trackingLeftHand, b.trackingRightHand, b.trackingLeftFoot, b.trackingRightFoot, b.trackingEyes, b.trackingMouth, b.trackingLeftFingers, b.trackingRightFingers },
                    Is.All.EqualTo(VRC_AnimatorTrackingControl.TrackingType.NoChange));
            Assert.That(behaviours.OfType<VRCAvatarParameterDriver>().SelectMany(b => b.parameters).Select(p => p.name), Is.All.StartsWith(BuildPass.Param + "/"));
            Assert.That(behaviours, Is.All.InstanceOf<VRCAnimatorTemporaryPoseSpace>().Or.InstanceOf<VRCAnimatorTrackingControl>().Or.InstanceOf<VRCAvatarParameterDriver>());
            var read = Ours().SelectMany(Ways).SelectMany(t => t.conditions).Select(c => c.parameter).Distinct().Where(p => !p.StartsWith(BuildPass.Param + "/"));
            Assert.That(read, Is.EquivalentTo(FromVRChat), "only what VRChat itself says");
            foreach (var layer in Ours().Skip(1))
                Assert.That(States(layer).SelectMany(s => UnityEditor.AnimationUtility.GetCurveBindings((AnimationClip)s.motion)).Select(b => b.propertyName).Distinct(), Is.EqualTo(new[] { BuildPass.Param + "/Clock" }), "nothing but Body moves the body");
        }

        [Test] public void The_layers_are_the_same_for_any_number_of_shoes()
        {
            string[] Count() => Ours().Select(l => $"{l.name}: {States(l).Count()}").ToArray();
            Scanned(); Build();
            Assert.That(Count(), Is.EqualTo(new[] { "ShoeHeight Body: 4", "ShoeHeight Stance: 5", "ShoeHeight View: 13" }));
            After(); Before();
            Shoe(Scanned(), "Boots").use = false; Build();
            Assert.That(Count(), Is.EqualTo(new[] { "ShoeHeight Body: 3", "ShoeHeight Stance: 5", "ShoeHeight View: 13" }));
        }

        // ---- height and viewpoint ----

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

        // Levels: 0 the main shoe, 1 +50 mm, 2 +15 mm, 3 -10 mm. In bare feet the viewpoint is 10 mm lower, which counts as less upright.
        [TestCase(1f), TestCase(0.5f)] public void The_view_moves_when_VRChat_plays_the_standing_pose_upright_and_still(float size)
        {
            go.transform.localScale = Vector3.one * size; avatar.ViewPosition *= size; // the way everybody scales an avatar
            Scanned(); Build();
            var idle = States(Ours()[2]).Single(s => s.name == "Aligned");
            var starts = idle.transitions.Where(t => t.destinationState.name == "Follow").ToList();
            Assert.That(starts, Has.Count.EqualTo(2));
            AnimatorStateTransition vr = starts[0], desktop = starts[1];
            Assert.That(Conditions(vr), Does.StartWith("VRMode:NotEqual:0 Align:Equals:1 Seated:IfNot:0 VelocityMagnitude:Less:0.05 Upright:Greater:"));
            Assert.That(vr.conditions.Single(c => c.parameter == "Upright").threshold, Is.EqualTo(0.97f - 0.010f / Mannequin.ViewHeight).Within(3e-4f));
            Assert.That(Conditions(desktop), Is.EqualTo("VRMode:Equals:0 Align:NotEqual:0 Seated:IfNot:0"));
        }

        [Test] public void Nothing_is_measured_while_VRChat_poses_the_body()
        {
            Scanned(); Build();
            var view = States(Ours()[2]).ToDictionary(s => s.name);
            string[] Ways(string from, string to) => view[from].transitions.Where(t => t.destinationState == view[to]).Select(Conditions).ToArray();
            Assert.That(Ways("Aligned", "Not now"), Does.Contain("Align:NotEqual:0 AFK:If:0"));
            Assert.That(view["Aligned"].transitions.First().destinationState, Is.SameAs(view["Not now"]), "before anything is measured");
            Assert.That(Ways("Not now", "Let them finish"), Has.Length.EqualTo(2).And.All.EndsWith("AFK:IfNot:0"), "one for VR, one for the desktop");
            Assert.That(view["Not now"].transitions, Has.Length.EqualTo(2));
        }

        [Test] public void The_hips_are_given_back_to_tracking()
        {
            Scanned(); Build();
            VRC_AnimatorTrackingControl.TrackingType? Hips(AnimatorState s) => s.behaviours.OfType<VRCAnimatorTrackingControl>().SingleOrDefault()?.trackingHip;
            var ours = Ours().SelectMany(States).ToList();
            Assert.That(ours.Where(s => Hips(s) == VRC_AnimatorTrackingControl.TrackingType.Animation).Select(s => s.name), Is.EqualTo(new[] { "Follow" }));
            // Every way on from there leads to a state that gives them back, and there is always a way on.
            var seen = new HashSet<AnimatorState>(); var next = new Queue<AnimatorState>(ours.Where(s => s.name == "Follow"));
            while (next.Count > 0)
            {
                var state = next.Dequeue();
                Assert.That(state.transitions.Any(t => t.conditions.Length == 0 && t.hasExitTime), Is.True, state.name);
                foreach (var to in state.transitions.Select(t => t.destinationState).Where(t => Hips(t) != VRC_AnimatorTrackingControl.TrackingType.Tracking))
                { Assert.That(to.name, Does.StartWith("Follow ")); if (seen.Add(to)) next.Enqueue(to); }
            }
            Assert.That(seen, Has.Count.EqualTo(2));
        }

        [Test] public void Getting_up_matters_on_the_desktop_and_after_a_seat()
        {
            Scanned(); Build();
            var controller = Controller(Kind.Base);
            using (var play = new Player(go, controller))
            {
                int layer = Array.FindIndex(controller.layers, l => l.name == "ShoeHeight Stance");
                string After(string name, float value, float seconds = 0.1f)
                {
                    play.Set(name, value); play.Run(Mathf.RoundToInt(seconds / 0.02f));
                    return new[] { "Standing", "Crouching", "Prone", "Seated", "Out of the seat" }.Single(n => play.animator.GetCurrentAnimatorStateInfo(layer).IsName(n));
                }
                Assert.That(After("VRMode", 1), Is.EqualTo("Standing"));
                foreach (float height in new[] { 0.9f, 0.5f, 0.3f, 1 }) Assert.That(After("Upright", height), Is.EqualTo("Standing"), "in VR the headset takes the viewpoint along");
                foreach (int vr in new[] { 1, 0 })
                {
                    After("VRMode", vr);
                    Assert.That(After("Seated", 1), Is.EqualTo("Seated"));
                    Assert.That(After("Seated", 0), Is.EqualTo("Out of the seat"));
                }
                Assert.That(After("Upright", 0.5f), Is.EqualTo("Crouching"));
                Assert.That(After("Upright", 0.3f), Is.EqualTo("Prone"));
                Assert.That(After("Upright", 1), Is.EqualTo("Standing"));
            }
            var asking = States(Ours()[1]).SelectMany(s => s.behaviours.OfType<VRCAvatarParameterDriver>().SelectMany(b => b.parameters).Select(p => $"{s.name}: {p.name} {p.value}"));
            Assert.That(asking, Is.EquivalentTo(new[] { $"Standing: {Raise.Align} {Raise.Now}", $"Crouching: {Raise.Align} {Raise.Now}", $"Prone: {Raise.Align} {Raise.Now}", $"Out of the seat: {Raise.Align} {Raise.Later}" }));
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
