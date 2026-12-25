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
    /// The Play mode check without a window, for scripts and agents. Do not add -quit; it ends by itself with exit code 0 (pass), 1 (fail) or 2 (never got to run), and leaves <see cref="PlayProbe.Result"/>.
    /// <code>Unity.exe -batchmode -projectPath PROJECT -executeMethod ShoeHeightSync.Dev.Batch.Probe -shoeProbe vr -logFile probe.log</code>
    /// What to check, words joined by hyphens: <c>vr</c> or <c>desktop</c>; <c>alone</c> without any pose tool on the avatar; <c>storm</c> for random events instead of the steps, and <c>storm2</c>, <c>storm3</c> and so on for others.
    /// One of them takes about a minute. Several copies of the project can do them side by side.
    /// </summary>
    public static class Batch
    {
        const string Running = "ShoeHeightSync.Dev.Batch";
        const double Patience = 400;

        static string[] Words
        {
            get
            {
                var args = System.Environment.GetCommandLineArgs().ToList();
                int at = args.IndexOf("-shoeProbe");
                return at >= 0 && at + 1 < args.Count ? args[at + 1].Split('-') : new string[0];
            }
        }
        static bool Asked(string word) => Words.Contains(word);
        static int Storm => Words.Where(w => w.StartsWith("storm")).Select(w => int.TryParse(w.Substring(5), out int n) ? n : 1).FirstOrDefault();

        public static void Probe()
        {
            EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects);
            var avatar = Mannequin.Create(true, !Asked("alone")).GetComponent<VRCAvatarDescriptor>();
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
            bool started = false;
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
                    PlayProbe.RunOnMannequin(!Asked("desktop"), Storm, !Asked("alone"));
                    return;
                }
                var text = File.ReadAllText(PlayProbe.Result);
                if (text.Contains("PASS") || text.Contains("FAIL")) End(text.Contains("FAIL") ? 1 : 0);
            }
            void End(int code) { EditorApplication.update -= Wait; SessionState.EraseBool(Running); EditorApplication.Exit(code); }
            EditorApplication.update += Wait;
        }
    }
}
#endif
