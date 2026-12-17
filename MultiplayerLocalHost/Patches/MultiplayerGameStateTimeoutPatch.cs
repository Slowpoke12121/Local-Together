using System;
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
                var routine = CoroutineHelpers.ExecuteAfterDelayCoroutine(action, ExtendedTimeoutSeconds);
                var coroutine = __instance.StartCoroutine(routine);
                _timeoutField.SetValue(__instance, coroutine);
                ModLog.Info($"Timeout patch: game-state timeout extended to {ExtendedTimeoutSeconds}s (slow song download allowed)");
            }
            catch (Exception e)
            {
                ModLog.Warn($"Timeout patch error: {e.Message}");
            }
        }
    }
}
