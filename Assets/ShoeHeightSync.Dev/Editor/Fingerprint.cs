using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace ShoeHeightSync.Dev
{
    /// <summary>
    /// Writes down everything in a built controller that is not ours: layers, states, motions, behaviours and transitions.
    /// Left out are parameter drivers that only write a parameter of ours, see <see cref="IsOurs"/>.
    /// The text has to be the same whether the avatar was built with this tool or without it. That is what "does not interfere" means here.
    /// </summary>
    public static class Fingerprint
    {
        public const string Ours = "ShoeHeight";

        public static string Of(AnimatorController controller)
        {
            var text = new StringBuilder();
            var known = new Dictionary<Object, string>();
            var layers = controller.layers;
            foreach (var layer in layers.Where(l => !l.name.StartsWith(Ours)))
            {
                text.AppendLine($"LAYER {layer.name} weight {layer.defaultWeight} {layer.blendingMode} ik {layer.iKPass} mask {(layer.avatarMask ? layer.avatarMask.name : "-")} synced to {(layer.syncedLayerIndex < 0 ? "-" : layers[layer.syncedLayerIndex].name)}");
                if (layer.stateMachine) Machine(layer.stateMachine, " ");
            }
            return text.ToString();

            void Machine(AnimatorStateMachine machine, string indent)
            {
                text.AppendLine($"{indent}MACHINE {machine.name} default {Name(machine.defaultState)}{Behaviours(machine.behaviours)}");
                foreach (var t in machine.anyStateTransitions) text.AppendLine($"{indent} any{Transition(t)}");
                foreach (var t in machine.entryTransitions) text.AppendLine($"{indent} entry{Transition(t)}");
                foreach (var s in machine.states.Select(s => s.state))
                {
                    text.AppendLine($"{indent} STATE {s.name} speed {s.speed} {s.speedParameterActive} {s.speedParameter} time {s.timeParameterActive} {s.timeParameter} wd {s.writeDefaultValues} mirror {s.mirror} {s.mirrorParameterActive} {s.mirrorParameter} offset {s.cycleOffset} feet {s.iKOnFeet} motion {Motion(s.motion)}{Behaviours(s.behaviours)}");
                    foreach (var t in s.transitions) text.AppendLine($"{indent}  to{Transition(t)}");
                }
                foreach (var sub in machine.stateMachines)
                {
                    foreach (var t in machine.GetStateMachineTransitions(sub.stateMachine)) text.AppendLine($"{indent} leaving {sub.stateMachine.name}{Transition(t)}");
                    Machine(sub.stateMachine, indent + " ");
                }
            }
        }

        /// <summary>Name, and type with default value, of every parameter that is not ours.</summary>
        public static Dictionary<string, string> Parameters(AnimatorController controller) =>
            controller.parameters.Where(p => !p.name.StartsWith(BuildPass.Param)).ToDictionary(p => p.name, p => $"{p.type} {p.defaultFloat} {p.defaultInt} {p.defaultBool}");

        static string Name(Object o) => o ? o.name : "-";

        static string Transition(AnimatorTransitionBase t)
        {
            var text = $" {(t.isExit ? "EXIT" : t.destinationState ? t.destinationState.name : Name(t.destinationStateMachine))} mute {t.mute} solo {t.solo} if {string.Join(" & ", t.conditions.Select(c => $"{c.parameter} {c.mode} {c.threshold}"))}";
            return t is AnimatorStateTransition s ? $"{text} time {s.hasExitTime} {s.exitTime} duration {s.duration} {s.hasFixedDuration} offset {s.offset} {s.interruptionSource} {s.orderedInterruption} {s.canTransitionToSelf}" : text;
        }

        /// <summary>A message from the state of another tool to us, see Raise.Listen. It changes nothing for the tool.</summary>
        public static bool IsOurs(StateMachineBehaviour b) => b is VRCAvatarParameterDriver driver && driver.localOnly && driver.parameters.Count > 0 && driver.parameters.All(p => p.name.StartsWith(BuildPass.Param + "/"));

        // The order matters: VRChat runs them one after the other.
        static string Behaviours(StateMachineBehaviour[] all) => string.Concat(all.Where(b => !IsOurs(b)).Select(b => $" [{(b ? b.GetType().Name + " " + EditorJsonUtility.ToJson(b) : "missing")}]"));

        static string Motion(Motion motion)
        {
            if (motion is BlendTree tree)
                return $"({tree.name} {tree.blendType} {tree.blendParameter} {tree.blendParameterY}: {string.Join(", ", tree.children.Select(c => $"{c.threshold} {c.position} {c.timeScale} {c.cycleOffset} {c.directBlendParameter} {Motion(c.motion)}"))})";
            if (!(motion is AnimationClip clip)) return "-";
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            var curves = AnimationUtility.GetCurveBindings(clip).Where(b => !b.propertyName.StartsWith(BuildPass.Param)) // copies of outfit switches, see BuildPass.Builder.Signal
                .Select(b => $"{b.path}:{b.type.Name}.{b.propertyName}={string.Join(";", AnimationUtility.GetEditorCurve(clip, b).keys.Select(k => $"{k.time} {k.value} {k.inTangent} {k.outTangent}"))}")
                .Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip).Select(b => $"{b.path}:{b.type.Name}.{b.propertyName}={string.Join(";", AnimationUtility.GetObjectReferenceCurve(clip, b).Select(k => $"{k.time} {Name(k.value)}"))}"));
            using var hash = System.Security.Cryptography.MD5.Create();
            var sum = System.BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", curves.OrderBy(c => c, System.StringComparer.Ordinal))))).Replace("-", "");
            return $"{clip.name} {clip.length} {clip.isLooping} level {settings.level} y {settings.loopBlendPositionY} additive {settings.hasAdditiveReferencePose} {sum}";
        }
    }
}
