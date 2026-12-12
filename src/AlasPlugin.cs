using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace Alas
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class AlasPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.darkskies.alas";
        public const string PluginName = "DarkSkies ALAS";
        public const string PluginVersion = "1.0.4";

        public static AlasPlugin Instance { get; private set; }
        public static ManualLogSource Log { get; private set; }

        public static ConfigEntry<float> ApogeeBoost;
        public static ConfigEntry<float> ScannerKm;
        public static ConfigEntry<float> JammerKm;
        public static ConfigEntry<float> BreakerKm;
        public static ConfigEntry<float> LifetimeMinutes;

        private Harmony _harmony;
        private float _nextScan;

        public static float LifetimeSeconds => Mathf.Max(1f, LifetimeMinutes.Value) * 60f;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            ApogeeBoost = Config.Bind(
                "Flight",
                "ApogeeBoost",
                1.12f,
                "Thrust multiplier versus a stock Piledriver. About 1.12 reaches 300,000 ft.");
            ScannerKm = Config.Bind("Zone", "ScannerKm", 20f, "Skyscanner circle and detection radius, in kilometers.");
            JammerKm = Config.Bind("Zone", "JammerKm", 15f, "Skyjammer circle and jamming radius, in kilometers.");
            BreakerKm = Config.Bind("Zone", "BreakerKm", 10f, "Skybreaker circle and EMP radius, in kilometers.");
            LifetimeMinutes = Config.Bind(
                "Zone",
                "LifetimeMinutes",
                15f,
                "How long a satellite stays up after it reaches apogee, in real minutes.");

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(Assembly.GetExecutingAssembly());
            PatchSpawn();
            PatchGun();
            Logger.LogInfo("ALAS " + PluginVersion + " loaded.");
        }

        private void PatchGun()
        {
            var method = AccessTools.DeclaredMethod(typeof(Gun), "Fire");
            if (method == null)
                return;
            _harmony.Patch(method, prefix: new HarmonyMethod(typeof(AlasPatches), nameof(AlasPatches.BlockGun)));
        }

        private void PatchSpawn()
        {
            var type = AccessTools.TypeByName("Mirage.ServerObjectManager");
            var identity = AccessTools.TypeByName("Mirage.NetworkIdentity");
            var method = type == null || identity == null
                ? null
                : AccessTools.Method(type, "Spawn", new[] { identity });
            if (method == null)
            {
                Logger.LogError("Could not patch Mirage.ServerObjectManager.Spawn. Satellites will not be identified.");
                return;
            }
            _harmony.Patch(
                method,
                prefix: new HarmonyMethod(typeof(AlasPatches), nameof(AlasPatches.BeforeNetworkSpawn)),
                postfix: new HarmonyMethod(typeof(AlasPatches), nameof(AlasPatches.AfterNetworkSpawn)));
        }

        private void Update()
        {
            if (Time.unscaledTime < _nextScan)
                return;
            _nextScan = Time.unscaledTime + 3f;
            AlasCatalog.TryInstall();
        }

        private void OnDestroy()
        {
            _harmony?.UnpatchSelf();
        }
    }
}
