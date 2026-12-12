using System.Reflection;
using HarmonyLib;
using Mirage;
using NuclearOption.Networking;
using UnityEngine;

namespace Alas
{
    internal static class AlasPatches
    {
        private static readonly FieldInfo MountField = typeof(Weapon).GetField("mount", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo HardpointField = typeof(Weapon).GetField("hardpoint", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo MissileField = typeof(MissileLauncher).GetField("missile", BindingFlags.Instance | BindingFlags.NonPublic);

        [HarmonyPatch(typeof(MissileLauncher), "Fire")]
        private static class LauncherFire
        {
            private static bool Prefix(MissileLauncher __instance) => Prepare(__instance);
        }

        [HarmonyPatch(typeof(MountedMissile), "Fire")]
        private static class MountedFire
        {
            private static bool Prefix(MountedMissile __instance) => Prepare(__instance);
        }

        private static bool Prepare(Weapon weapon)
        {
            if (weapon != null && weapon.attachedUnit is Aircraft aircraft && AlasSatellite.IsEmp(aircraft))
                return false;
            if (weapon == null)
                return true;
            var mount = MountField != null ? MountField.GetValue(weapon) as WeaponMount : null;
            if (mount == null && HardpointField != null && HardpointField.GetValue(weapon) is Hardpoint hardpoint)
                mount = hardpoint.GetMount();
            var kind = AlasCatalog.ByKey(mount != null ? mount.jsonKey : null);
            if (kind == null)
                return true;
            weapon.info = kind.Info;
            if (weapon is MissileLauncher && MissileField != null && kind.MissileTemplate != null)
                MissileField.SetValue(weapon, kind.MissileTemplate);
            return true;
        }

        public static bool BlockGun(Gun __instance)
        {
            return !(__instance.attachedUnit is Aircraft aircraft) || !AlasSatellite.IsEmp(aircraft);
        }

        public static void BeforeNetworkSpawn(NetworkIdentity identity)
        {
            if (identity == null)
                return;
            Adopt(identity.gameObject);
        }

        public static void AfterNetworkSpawn(NetworkIdentity identity)
        {
            if (identity == null)
                return;
            var missile = identity.GetComponent<Missile>();
            if (missile == null)
                return;
            var sat = missile.GetComponent<AlasSatellite>();
            if (sat != null)
                sat.AttachCommand();
        }

        public static void Adopt(Missile missile)
        {
            if (missile == null)
                return;
            if (!missile.gameObject.activeSelf)
                missile.gameObject.SetActive(true);
            var tag = missile.GetComponent<AlasPrefabTag>();
            if (tag != null && !string.IsNullOrEmpty(tag.DisplayName))
            {
                if (missile.unitName != tag.DisplayName)
                    missile.unitName = tag.DisplayName;
                if (missile.NetworkunitName != tag.DisplayName)
                    missile.NetworkunitName = tag.DisplayName;
                AlasSatellite.Ensure(missile, tag.DisplayName);
                return;
            }
            AlasSatellite.Ensure(missile, missile.NetworkunitName);
        }

        private static void Adopt(GameObject gameObject)
        {
            if (gameObject == null)
                return;
            var tag = gameObject.GetComponent<AlasPrefabTag>();
            if (tag == null)
                return;
            if (!gameObject.activeSelf)
                gameObject.SetActive(true);
            Adopt(gameObject.GetComponent<Missile>());
        }

        [HarmonyPatch(typeof(Unit), "set_NetworkunitName")]
        private static class UnitName
        {
            private static void Postfix(Unit __instance, string value)
            {
                if (__instance is Missile missile)
                    Adopt(missile);
            }
        }

        [HarmonyPatch(typeof(Missile), "OnStartClient")]
        private static class ClientStart
        {
            private static void Postfix(Missile __instance)
            {
                Adopt(__instance);
                var sat = __instance != null ? __instance.GetComponent<AlasSatellite>() : null;
                if (sat != null)
                    sat.AttachCommand();
            }
        }

        [HarmonyPatch(typeof(Missile), "OnStartServer")]
        private static class ServerStart
        {
            private static void Postfix(Missile __instance)
            {
                Adopt(__instance);
            }
        }

        [HarmonyPatch(typeof(Missile), "ServerFixedUpdate")]
        private static class ServerTick
        {
            private static void Prefix(Missile __instance)
            {
                var sat = __instance.GetComponent<AlasSatellite>();
                if (sat != null && !sat.Holding)
                    sat.Guide();
            }

            private static void Postfix(Missile __instance)
            {
                var sat = __instance.GetComponent<AlasSatellite>();
                if (sat != null && sat.Holding)
                    sat.Pin();
            }
        }

        [HarmonyPatch(typeof(UnitCommand), nameof(UnitCommand.SetDestination))]
        private static class MapPoint
        {
            private static void Prefix(UnitCommand __instance, GlobalPosition waypoint)
            {
                var sat = __instance != null ? __instance.GetComponent<AlasSatellite>() : null;
                if (sat == null)
                    return;
                // Local click only. The server still has to accept the same player.
                if (!GameManager.GetLocalPlayer(out Player player) || !SameFaction(__instance, player, false))
                    return;
                sat.SetMapPoint(waypoint);
            }
        }

        [HarmonyPatch(typeof(UnitCommand), "ServerSetDestination")]
        private static class MapPointServer
        {
            private static void Prefix(UnitCommand __instance, GlobalPosition waypoint, Player player)
            {
                var sat = __instance != null ? __instance.GetComponent<AlasSatellite>() : null;
                if (sat == null)
                    return;
                // A remote player must be on this missile's faction. A null player is a server-side order.
                if (player != null && !SameFaction(__instance, player, true))
                    return;
                sat.SetMapPoint(waypoint);
            }
        }

        private static bool SameFaction(UnitCommand command, Player player, bool allowAuthority)
        {
            if (player == null)
                return false;
            // HasAuthority here means the server owns that player object (the host), matching the stock command check.
            if (allowAuthority && player.HasAuthority)
                return true;
            var unit = command.GetComponent<Unit>();
            return unit != null && player.HQ != null && player.HQ == unit.NetworkHQ;
        }

        [HarmonyPatch(typeof(Missile), nameof(Missile.Detonate))]
        private static class NoSelfDestruct
        {
            private static bool Prefix(Missile __instance)
            {
                var sat = __instance.GetComponent<AlasSatellite>();
                return sat == null || sat.AllowDestroy;
            }
        }

        [HarmonyPatch(typeof(Missile), nameof(Missile.TakeDamage))]
        private static class NoteHit
        {
            private static void Prefix(Missile __instance, float pierceDamage, float blastDamage, float fireDamage)
            {
                if (pierceDamage <= 0f && blastDamage <= 0f && fireDamage <= 0f)
                    return;
                var sat = __instance.GetComponent<AlasSatellite>();
                if (sat != null)
                    sat.AllowDestroy = true;
            }
        }

        [HarmonyPatch(typeof(Encyclopedia), "AfterLoad", new System.Type[0])]
        private static class AfterEncyclopedia
        {
            private static void Postfix()
            {
                AlasCatalog.RegisterNetwork();
            }
        }

        [HarmonyPatch(typeof(HardpointSet), nameof(HardpointSet.SpawnMounts))]
        private static class OneRoundPerSelection
        {
            internal static Hardpoint Allowed;

            private static void Prefix(HardpointSet __instance, WeaponMount weaponMount)
            {
                Allowed = null;
                if (__instance == null || weaponMount == null || AlasCatalog.ByKey(weaponMount.jsonKey) == null)
                    return;
                if (AlasCatalog.IsPair(weaponMount.jsonKey))
                    return;
                var hardpoints = __instance.hardpoints;
                if (hardpoints == null)
                    return;
                for (int i = 0; i < hardpoints.Count; i++)
                {
                    var hardpoint = hardpoints[i];
                    if (hardpoint != null && hardpoint.transform != null && (hardpoint.part == null || !hardpoint.part.IsDetached()))
                    {
                        Allowed = hardpoint;
                        break;
                    }
                }
            }

            private static void Postfix()
            {
                Allowed = null;
            }
        }

        [HarmonyPatch(typeof(Hardpoint), nameof(Hardpoint.SpawnMount))]
        private static class SkipExtraHardpoints
        {
            private static bool Prefix(Hardpoint __instance, WeaponMount weaponMount)
            {
                var allowed = OneRoundPerSelection.Allowed;
                if (allowed == null || weaponMount == null || AlasCatalog.ByKey(weaponMount.jsonKey) == null)
                    return true;
                return ReferenceEquals(__instance, allowed);
            }

            private static void Postfix(GameObject __result, WeaponMount weaponMount)
            {
                if (__result == null || weaponMount == null || AlasCatalog.ByKey(weaponMount.jsonKey) == null)
                    return;
                if (!__result.activeSelf)
                    __result.SetActive(true);
            }
        }

        [HarmonyPatch(typeof(WeaponManager), nameof(WeaponManager.SpawnWeapons))]
        private static class MatchPiledriverCount
        {
            private static readonly FieldInfo AmmoField = typeof(Weapon).GetField("ammo", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            private static void Postfix(WeaponManager __instance)
            {
                var aircraft = __instance != null ? __instance.GetComponentInParent<Aircraft>() : null;
                if (aircraft == null || aircraft.weaponStations == null)
                    return;
                var stations = aircraft.weaponStations;
                for (int s = 0; s < stations.Count; s++)
                {
                    var station = stations[s];
                    if (station == null || station.Weapons == null || station.Weapons.Count == 0)
                        continue;
                    var mount = MountField.GetValue(station.Weapons[0]) as WeaponMount;
                    if (mount == null || AlasCatalog.ByKey(mount.jsonKey) == null)
                        continue;
                    var kept = new System.Collections.Generic.HashSet<UnityEngine.Transform>();
                    for (int i = station.Weapons.Count - 1; i >= 0; i--)
                    {
                        var weapon = station.Weapons[i];
                        if (weapon == null)
                        {
                            station.Weapons.RemoveAt(i);
                            continue;
                        }
                        var rack = weapon.transform.parent != null ? weapon.transform.parent : weapon.transform;
                        if (!kept.Add(rack))
                        {
                            station.Weapons.RemoveAt(i);
                            UnityEngine.Object.Destroy(weapon.gameObject);
                            continue;
                        }
                        if (AmmoField != null)
                            AmmoField.SetValue(weapon, 1);
                    }
                    station.AccountAmmo();
                }
            }
        }

        [HarmonyPatch(typeof(WeaponMount), nameof(WeaponMount.Initialize))]
        private static class KeepNames
        {
            private static void Postfix(WeaponMount __instance)
            {
                AlasCatalog.ApplyMount(__instance);
            }
        }

        [HarmonyPatch(typeof(WeaponManager), nameof(WeaponManager.RegisterWeapon))]
        private static class PairStation
        {
            private static void Prefix(Weapon weapon, WeaponMount weaponMount)
            {
                if (weapon == null || weaponMount == null || !AlasCatalog.IsPair(weaponMount.jsonKey))
                    return;
                if (weaponMount.info != null)
                    weapon.info = weaponMount.info;
            }
        }

        [HarmonyPatch(typeof(Radar), "Update")]
        private static class KeepRadarDisarmed
        {
            private static void Postfix(Radar __instance)
            {
                if (!AlasSatellite.EmpDeployed)
                    return;
                var aircraft = __instance.GetComponentInParent<Aircraft>();
                if (aircraft != null && AlasSatellite.IsEmp(aircraft))
                    __instance.activated = false;
            }
        }

        [HarmonyPatch(typeof(Radar), nameof(Radar.IsJammed))]
        private static class JamRadar
        {
            private static void Postfix(Radar __instance, ref bool __result)
            {
                if (__result || (!AlasSatellite.JamDeployed && !AlasSatellite.EmpDeployed))
                    return;
                var aircraft = __instance.GetComponentInParent<Aircraft>();
                if (aircraft != null && (AlasSatellite.IsJammed(aircraft) || AlasSatellite.IsEmp(aircraft)))
                    __result = true;
            }
        }

        [HarmonyPatch(typeof(TurbineEngine), nameof(TurbineEngine.GetThrust))]
        private static class EmpThrust
        {
            private static void Postfix(TurbineEngine __instance, ref float __result)
            {
                if (!AlasSatellite.EmpDeployed)
                    return;
                if (__instance.aircraft != null && AlasSatellite.IsEmp(__instance.aircraft))
                    __result = 0f;
            }
        }

        [HarmonyPatch(typeof(Aircraft), nameof(Aircraft.CmdToggleRadar))]
        private static class BlockRadarToggle
        {
            private static bool Prefix(Aircraft __instance)
            {
                return !AlasSatellite.IsEmp(__instance);
            }
        }

        [HarmonyPatch(typeof(Aircraft), nameof(Aircraft.CmdToggleIgnition))]
        private static class BlockIgnition
        {
            private static bool Prefix(Aircraft __instance)
            {
                return !AlasSatellite.IsEmp(__instance);
            }
        }

        [HarmonyPatch(typeof(Aircraft), nameof(Aircraft.Countermeasures))]
        private static class BlockCountermeasures
        {
            private static bool Prefix(Aircraft __instance, bool active)
            {
                return !active || !AlasSatellite.IsEmp(__instance);
            }
        }

        [HarmonyPatch(typeof(CountermeasureManager), nameof(CountermeasureManager.DeployCountermeasure))]
        private static class BlockDeploy
        {
            private static bool Prefix(CountermeasureManager __instance)
            {
                var aircraft = AircraftOf(__instance);
                return aircraft == null || !AlasSatellite.IsEmp(aircraft);
            }

            private static Aircraft AircraftOf(object manager)
            {
                var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var fields = manager.GetType().GetFields(flags);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (typeof(Aircraft).IsAssignableFrom(fields[i].FieldType))
                        return fields[i].GetValue(manager) as Aircraft;
                }
                return null;
            }
        }

        [HarmonyPatch(typeof(Weapon), nameof(Weapon.Fire))]
        private static class BlockWeaponFire
        {
            private static bool Prefix(Weapon __instance)
            {
                return !(__instance.attachedUnit is Aircraft aircraft) || !AlasSatellite.IsEmp(aircraft);
            }
        }

        [HarmonyPatch(typeof(WeaponManager), nameof(WeaponManager.Fire))]
        private static class BlockStationFire
        {
            private static bool Prefix(WeaponManager __instance)
            {
                var aircraft = __instance.GetComponentInParent<Aircraft>();
                return aircraft == null || !AlasSatellite.IsEmp(aircraft);
            }
        }

        [HarmonyPatch(typeof(WeaponManager), nameof(WeaponManager.FireGuns))]
        private static class BlockGuns
        {
            private static bool Prefix(WeaponManager __instance)
            {
                var aircraft = __instance.GetComponentInParent<Aircraft>();
                return aircraft == null || !AlasSatellite.IsEmp(aircraft);
            }
        }
    }
}
