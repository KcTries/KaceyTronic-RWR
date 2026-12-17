using HarmonyLib;

namespace TraditionalRWR
{
    // 0.35's cold-start boot (BootHandler): when the player spawns landed in
    // the cockpit, Start() sets BootHandler.IsBooting and waits for the first
    // throttle input, which turns the engine on (OnThrottleInit) and plays
    // the game's boot sequence. The RWR stays dark until that moment, then
    // runs its own boot alongside it -- see RwrScopeController's power state.
    [HarmonyPatch(typeof(BootHandler), "Start")]
    internal static class BootHandlerStartPatch
    {
        private static void Postfix(Aircraft ___aircraft)
        {
            // Start() bails out early (no boot) for air spawns, external
            // camera, etc., leaving IsBooting false.
            if (BootHandler.IsBooting && ___aircraft != null)
            {
                RwrScopeController.GameBootPendingAircraft = ___aircraft;
            }
        }
    }

    [HarmonyPatch(typeof(BootHandler), "OnThrottleInit")]
    internal static class BootHandlerThrottleInitPatch
    {
        private static void Postfix(Aircraft ___aircraft)
        {
            RwrScopeController.GameBootStartedAircraft = ___aircraft;
        }
    }
}
