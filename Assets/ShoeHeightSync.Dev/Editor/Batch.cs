#if SHOE_AV3EMULATOR
using System.IO;
using System.Linq;
using Lyuma.Av3Emulator.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace ShoeHeightSync.Dev
{
    /// <summary>
    /// The Play mode check without a window, for scripts and agents: first on the desktop, then in VR with headset and controllers. Do not add -quit; it ends by itself with exit code 0 (pass), 1 (fail) or 2 (never got to run).
    /// <code>Unity.exe -batchmode -projectPath PROJECT -executeMethod ShoeHeightSync.Dev.Batch.Probe -logFile probe.log</code>
    /// </summary>
    public static class Batch
    {
        const string Running = "ShoeHeightSync.Dev.Batch";
        const double Patience = 300;
        /// <summary>The report of the desktop run. The one of the VR run stays in <see cref="PlayProbe.Result"/>.</summary>
        public const string Desktop = "Library/ShoeHeightSync/probe-desktop.txt";

        public static void Probe()
        {
            EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects);
            var avatar = Mannequin.Create(true).GetComponent<VRCAvatarDescriptor>();
            using (var feet = new Footwear(avatar)) Setup.Rescan(Setup.Create(avatar), feet);
            new GameObject("Avatars 3.0 Emulator Control").AddComponent<LyumaAv3Emulator>();
            if (File.Exists(PlayProbe.Result)) File.Delete(PlayProbe.Result);
            SessionState.SetBool(Running, true);
            EditorApplication.EnterPlaymode();
            Resume();
        }

        // Entering Play mode normally reloads all scripts and forgets the callback, so this picks it up again. Projects can switch that off.
        [InitializeOnLoadMethod]
        static void Resume()
        {
            if (!SessionState.GetBool(Running, false)) return;
            double start = EditorApplication.timeSinceStartup;
            bool started = false, vr = false, failed = false;
            void Wait()
            {
                if (EditorApplication.timeSinceStartup - start > Patience) { Debug.LogError("[ShoeHeightSync probe] gave up waiting"); End(2); return; }
                if (!EditorApplication.isPlaying) return;
                EditorApplication.QueuePlayerLoopUpdate();
                if (!started)
                {
                    var me = Object.FindObjectsOfType<LyumaAv3Runtime>().FirstOrDefault(r => r.name == Mannequin.Name);
                    if (!me || !me.IntToIndex.ContainsKey(Raise.Level) || Time.time < 3) return;
                    started = true;
                    PlayProbe.RunOnMannequin(vr);
                    return;
                }
                var text = File.ReadAllText(PlayProbe.Result);
                if (!text.Contains("PASS") && !text.Contains("FAIL")) return;
                failed |= text.Contains("FAIL");
                if (vr) { End(failed ? 1 : 0); return; }
                File.Copy(PlayProbe.Result, Desktop, true);
                vr = true; started = false;
            }
            void End(int code) { EditorApplication.update -= Wait; SessionState.EraseBool(Running); EditorApplication.Exit(code); }
            EditorApplication.update += Wait;
        }
    }
}
#endif
