using System.Collections;
using HarmonyLib;
using UnityEngine;

namespace Relay.Patches;

/// <summary>
/// Relay's only clock. The bridge does all of its Photon work from the coroutine started here,
/// which exists solely while a level is running.
///
/// This shape is not incidental — it is the fix. The first version of this bridge (shipped
/// inside Improve 1.1.5) subscribed to Photon's EventReceived at plugin Awake and read
/// PhotonNetwork state from a per-frame Update, so it was live throughout connecting, picking
/// a region and sitting in the lobby. Multiplayer broke: the public server list would not
/// populate and choosing a region hung the game on a loading screen forever, with no exception
/// anywhere in the log. Improve 1.1.9 moved the same bridge code onto an in-level coroutine and
/// the connect flow came back, which is the only evidence anyone has about the cause.
///
/// So: no Photon at plugin load, no Photon per frame, nothing outside a level.
/// </summary>
[HarmonyPatch]
internal static class RelayPatch
{
    private static Coroutine? _tick;

    /// <summary>
    /// A player entered the level. Starts the tick. Level-gated and fully guarded: this fires
    /// from a PUN RPC handler (AddToStatsManagerRPC) during the join/scene-sync handshake, so
    /// it must do nothing while the game is still connecting or loading, and an exception here
    /// would propagate back into the game's RPC dispatch.
    /// </summary>
    [HarmonyPatch(typeof(StatsManager), nameof(StatsManager.PlayerAdd))]
    [HarmonyPostfix]
    private static void PlayerAdd_Postfix()
    {
        try
        {
            if (!SemiFunc.RunIsLevel()) return;
            if (PlayerAvatar.instance == null) return;
            StartTick();
        }
        catch (System.Exception ex)
        {
            Relay.Logger.LogDebug($"Relay start skipped: {ex.Message}");
        }
    }

    /// <summary>Leaving a level: stop ticking and take the bridge down with it, so Relay is
    /// never subscribed to Photon outside a level.</summary>
    [HarmonyPatch(typeof(SemiFunc), nameof(SemiFunc.OnSceneSwitch))]
    [HarmonyPrefix]
    private static void OnSceneSwitch_Prefix() => StopTick();

    /// <summary>The run was reset (team wipe / new game) — stand down.</summary>
    [HarmonyPatch(typeof(RunManager), nameof(RunManager.ResetProgress))]
    [HarmonyPostfix]
    private static void ResetProgress_Postfix() => StopTick();

    private static void StartTick()
    {
        if (_tick != null) return;
        _tick = Relay.Instance.StartCoroutine(TickLoop());
    }

    private static void StopTick()
    {
        RelayBridge.Teardown();
        if (_tick != null)
        {
            Relay.Instance.StopCoroutine(_tick);
            _tick = null;
        }
    }

    private static IEnumerator TickLoop()
    {
        while (SemiFunc.RunIsLevel())
        {
            RelayBridge.Tick();   // guarded internally
            yield return new WaitForSeconds(0.5f);
        }

        RelayBridge.Teardown();
        _tick = null;
    }
}
