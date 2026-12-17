using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using MultiplayerLocalHost.Services;
using UnityEngine;

namespace MultiplayerLocalHost.Patches
{
    /// <summary>
    /// v3.1.2: the gameplay MultiplayerController waits only 20 s for the
    /// GetMultiplayerGameState RPC (private const kGetMultiplayerGameStateTimeoutSeconds = 20f).
    /// While a joiner downloads a song from the host over Radmin, that window is too short
    /// for slow/large maps: the client disconnects with DisconnectedReason.Timeout and
    /// MpLevelLoader cancels the ongoing DownloadZIP ("cancelled by game").
    ///
    /// When our local server is selected (LocalHostManager.IsLocalServerActive) the timeout
    /// coroutine started in MultiplayerController.Start is replaced with a longer one
    /// (v3.4.6: 1800 s) that invokes the same private HandleInitialGetGameStateFailed handler.
    /// Vanilla multiplayer (official server) is untouched.
    /// </summary>
    [HarmonyPatch(typeof(MultiplayerController), "Start")]
    static class MultiplayerGameStateTimeoutPatch
    {
        // v3.4.6: 300 s was still not enough for slow Radmin transfers of big maps.
        private const float ExtendedTimeoutSeconds = 1800f;
        // v3.6.18: when nothing is downloading the game-state wait stays short (a vanished host
        // used to leave the client "connecting" for 30 minutes).
        private const float IdleTimeoutSeconds = 60f;

        private static readonly FieldInfo _timeoutField =
            typeof(MultiplayerController).GetField("_timeoutGetGameStateCoroutine",
                BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly MethodInfo _handlerMethod =
            typeof(MultiplayerController).GetMethod("HandleInitialGetGameStateFailed",
                BindingFlags.Instance | BindingFlags.NonPublic);

        static void Postfix(MultiplayerController __instance)
        {
            try
            {
                if (!LocalHostManager.IsLocalServerActive)
                    return;
                if (_timeoutField == null || _handlerMethod == null)
                {
                    ModLog.Warn("Timeout patch: MultiplayerController members not found — game timeout not extended");
                    return;
                }

                // Start() starts the 20 s timeout only when the session is connecting/connected.
                if (!(_timeoutField.GetValue(__instance) is Coroutine old) || old == null)
                    return;

                __instance.StopCoroutine(old);
                var action = (Action)Delegate.CreateDelegate(typeof(Action), __instance, _handlerMethod);
                // v3.6.18: dynamic wait — sampled every frame, so a P2P transfer that STARTS after
                // this coroutine began still keeps the long deadline. Idle = 60 s without any
                // P2P download activity; hard cap 1800 s. Vanilla BeatSaver downloads do not
                // count (SongClientDownloader releases the counter before the BeatSaver fallback).
                var routine = WaitThenFail(action);
                var coroutine = __instance.StartCoroutine(routine);
                _timeoutField.SetValue(__instance, coroutine);
                ModLog.Info($"Timeout patch: game-state wait started (idle={IdleTimeoutSeconds}s, max={ExtendedTimeoutSeconds}s, downloads={SongClientDownloader.ActiveDownloads})");
            }
            catch (Exception e)
            {
                ModLog.Warn($"Timeout patch error: {e.Message}");
            }
        }

        /// <summary>
        /// v3.6.18: waits until the session answers (the coroutine is stopped by the game on
        /// success), or until the idle limit (no P2P download activity for 60 s) / the 1800 s
        /// hard cap is reached, then calls the vanilla failure handler.
        /// </summary>
        private static IEnumerator WaitThenFail(Action handler)
        {
            var start = Time.realtimeSinceStartup;
            var lastDownloadActivity = start;
            while (true)
            {
                var now = Time.realtimeSinceStartup;
                if (SongClientDownloader.ActiveDownloads > 0)
                    lastDownloadActivity = now;
                if (now - start >= ExtendedTimeoutSeconds)
                {
                    ModLog.Info($"Timeout patch: game-state wait hit the {ExtendedTimeoutSeconds}s cap (downloads={SongClientDownloader.ActiveDownloads})");
                    break;
                }
                if (now - lastDownloadActivity >= IdleTimeoutSeconds)
                    break;
                yield return null;
            }
            handler();
        }
    }
}
