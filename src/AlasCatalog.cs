using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Alas
{
    internal enum AlasRole
    {
        Scanner,
        Jammer,
        Emp
    }

    internal sealed class AlasKind
    {
        public string Key;
        public string DisplayName;
        public string Description;
        public Color Color;
        public AlasRole Role;
        public float RadiusMeters;
        public WeaponInfo Info;
        public GameObject MissileTemplate;
        public readonly List<AlasVariant> Variants = new List<AlasVariant>();
    }

    internal sealed class AlasVariant
    {
        public string Key;
        public int Count;
        public WeaponMount Mount;
        public AlasKind Kind;
        public WeaponInfo Info;
    }

    internal static class AlasCatalog
    {
        private static readonly string[] PiledriverKeys =
        {
            "BallisticMissile1_single",
            "BallisticMissile1_tacNuke_single",
            "BallisticMissile1_internalx2",
            "BallisticMissile1_tacNuke_internalx2"
        };

        private static readonly List<AlasKind> Kinds = new List<AlasKind>();
        private static bool _built;
        private static GameObject _holder;

        public static IReadOnlyList<AlasKind> All => Kinds;

        public static AlasKind ByKey(string key)
        {
            if (string.IsNullOrEmpty(key))
                return null;
            for (int i = 0; i < Kinds.Count; i++)
            {
                var kind = Kinds[i];
                if (kind.Key == key)
                    return kind;
                for (int v = 0; v < kind.Variants.Count; v++)
                {
                    if (kind.Variants[v].Key == key)
                        return kind;
                }
            }
            return null;
        }

        public static string SelectionName(string display, int count)
        {
            return count > 1 ? display + " x" + count : display;
        }

        public static AlasKind ByDisplay(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;
            for (int i = 0; i < Kinds.Count; i++)
            {
                if (Kinds[i].DisplayName == name)
                    return Kinds[i];
            }
            return null;
        }

        public static void TryInstall()
        {
            try
            {
                if (!_built && !Build())
                    return;
                InjectAll();
            }
            catch (Exception ex)
            {
                AlasPlugin.Log.LogWarning("ALAS install pass failed: " + ex.Message);
            }
        }

        private static bool Build()
        {
            if (Encyclopedia.WeaponLookup == null)
                return false;

            var sources = new List<WeaponMount>();
            for (int i = 0; i < PiledriverKeys.Length; i++)
            {
                var source = FindMount(PiledriverKeys[i]);
                if (source != null && source.prefab != null && source.info != null && source.info.weaponPrefab != null)
                    sources.Add(source);
            }
            if (sources.Count == 0)
                return false;

            _holder = new GameObject("ALAS Missile Templates");
            _holder.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(_holder);

            var made = new List<AlasKind>
            {
                MakeKind(sources[0], "ALAS_Skyscanner", "Skyscanner RAD ALAS",
                    "Lofts a radar satellite and stations it above the selected target. Hostile units inside the green circle are detected until it expires.",
                    new Color(0.15f, 0.9f, 0.25f, 0.55f), AlasRole.Scanner, AlasPlugin.ScannerKm.Value),
                MakeKind(sources[0], "ALAS_Skyjammer", "Skyjammer JAM ALAS",
                    "Lofts a jamming satellite and stations it above the selected target. Aircraft inside the red circle have their radar jammed while they remain inside.",
                    new Color(0.95f, 0.15f, 0.12f, 0.55f), AlasRole.Jammer, AlasPlugin.JammerKm.Value),
                MakeKind(sources[0], "ALAS_Skybreaker", "Skybreaker EMP ALAS",
                    "Lofts an EMP satellite and stations it above the selected target. Aircraft inside the blue circle lose engines, weapons, radar, and countermeasures, and their screens blue-screen. Flight assist is forced off inside the circle and can be switched back on after leaving it.",
                    new Color(0.25f, 0.45f, 1f, 0.55f), AlasRole.Emp, AlasPlugin.BreakerKm.Value)
            };

            for (int k = 0; k < made.Count; k++)
            {
                AddVariant(made[k], sources[0], 1);
                AddVariant(made[k], sources[0], 2);
            }
            Kinds.AddRange(made);

            _built = true;
            RegisterNetwork();
            AlasPlugin.Log.LogInfo(
                "Registered Skyscanner RAD, Skyjammer JAM, and Skybreaker EMP. Per round: "
                + made[0].Info.costPerRound.ToString("0.00") + " / "
                + made[1].Info.costPerRound.ToString("0.00") + " / "
                + made[2].Info.costPerRound.ToString("0.00") + ".");
            return true;
        }

        public static void RegisterNetwork()
        {
            if (!_built)
                return;
            var encyclopedia = Encyclopedia.i;
            if (encyclopedia == null || encyclopedia.IndexLookup == null || encyclopedia.weaponMounts == null)
                return;
            for (int i = 0; i < Kinds.Count; i++)
            {
                var variants = Kinds[i].Variants;
                for (int v = 0; v < variants.Count; v++)
                    RegisterMount(encyclopedia, variants[v].Mount);
            }
        }

        private static void RegisterMount(Encyclopedia encyclopedia, WeaponMount mount)
        {
            if (mount == null)
                return;
            if (!encyclopedia.weaponMounts.Contains(mount))
                encyclopedia.weaponMounts.Add(mount);
            if (Encyclopedia.WeaponLookup != null)
            {
                if (Encyclopedia.WeaponLookup.ContainsKey(mount.jsonKey))
                    Encyclopedia.WeaponLookup[mount.jsonKey] = mount;
                else
                    Encyclopedia.WeaponLookup.Add(mount.jsonKey, mount);
            }
            if (encyclopedia.IndexLookup.Contains(mount))
                return;
            ((INetworkDefinition)mount).LookupIndex = encyclopedia.IndexLookup.Count;
            encyclopedia.IndexLookup.Add(mount);
        }

        private static WeaponMount FindMount(string key)
        {
            if (Encyclopedia.WeaponLookup != null && Encyclopedia.WeaponLookup.TryGetValue(key, out var found) && found != null)
                return found;
            if (Encyclopedia.WeaponLookup == null)
                return null;
            foreach (var pair in Encyclopedia.WeaponLookup)
            {
                if (pair.Value != null && pair.Value.jsonKey == key)
                    return pair.Value;
            }
            return null;
        }

        public static bool IsPair(string key)
        {
            var variant = FindVariant(key);
            return variant != null && variant.Count > 1;
        }

        public static void ApplyMount(WeaponMount mount)
        {
            if (mount == null)
                return;
            var variant = FindVariant(mount.jsonKey);
            if (variant == null)
                return;
            mount.ammo = 1;
            mount.mountName = SelectionName(variant.Kind.DisplayName, variant.Count);
            if (variant.Info != null)
                mount.info = variant.Info;
            if (variant.Count <= 1 && variant.Kind.Info != null)
            {
                variant.Kind.Info.weaponName = variant.Kind.DisplayName;
                variant.Kind.Info.shortName = variant.Kind.DisplayName;
            }
        }

        public static int RoundCount(WeaponMount mount)
        {
            if (mount == null)
                return 1;
            var variant = FindVariant(mount.jsonKey);
            if (variant == null && mount != null)
            {
                for (int i = 0; i < Kinds.Count; i++)
                {
                    var variants = Kinds[i].Variants;
                    for (int v = 0; v < variants.Count; v++)
                    {
                        if (variants[v].Mount == mount)
                            variant = variants[v];
                    }
                }
            }
            if (variant != null)
                return variant.Count;
            int shown = ShownCount(mount.mountName);
            if (shown > 0)
                return shown;
            int active = ActiveWeapons(mount.prefab);
            if (active > 0)
                return active;
            return mount.ammo > 0 ? mount.ammo : 1;
        }

        private static int ShownCount(string mountName)
        {
            if (string.IsNullOrEmpty(mountName))
                return 0;
            int mark = mountName.LastIndexOf(" x", StringComparison.Ordinal);
            if (mark < 0)
                return 0;
            return int.TryParse(mountName.Substring(mark + 2), out int count) && count > 1 ? count : 0;
        }

        private static int ActiveWeapons(GameObject prefab)
        {
            if (prefab == null)
                return 0;
            return prefab.GetComponentsInChildren<Weapon>(false).Length;
        }

        private static float RoundPrice(float millions)
        {
            return Mathf.Round(millions * 100f) / 100f;
        }

        private static AlasKind MakeKind(WeaponMount template, string key, string display, string description, Color color, AlasRole role, float radiusKm)
        {
            var missile = UnityEngine.Object.Instantiate(template.info.weaponPrefab, _holder.transform);
            missile.name = key;
            var tag = missile.AddComponent<AlasPrefabTag>();
            tag.DisplayName = display;

            var info = ScriptableObject.CreateInstance<WeaponInfo>();
            CopyMembers(template.info, info);
            info.weaponName = display;
            info.shortName = display;
            info.description = description;
            info.weaponPrefab = missile;
            info.nuclear = false;
            info.strategic = false;
            info.name = key;
            // Per round. A paired mount bills two rounds, so it costs exactly twice the single.
            // Jammer is 20% over the Piledriver, Skybreaker 65%. Every kind is then 50% higher.
            float cost = info.costPerRound;
            if (role == AlasRole.Jammer)
                cost *= 1.2f;
            else if (role == AlasRole.Emp)
                cost *= 1.65f;
            info.costPerRound = RoundPrice(cost * 1.5f);

            return new AlasKind
            {
                Key = key,
                DisplayName = display,
                Description = description,
                Color = color,
                Role = role,
                RadiusMeters = Mathf.Max(1f, radiusKm) * 1000f,
                Info = info,
                MissileTemplate = missile
            };
        }

        private static AlasVariant FindVariant(string key)
        {
            if (string.IsNullOrEmpty(key))
                return null;
            for (int i = 0; i < Kinds.Count; i++)
            {
                var variants = Kinds[i].Variants;
                for (int v = 0; v < variants.Count; v++)
                {
                    if (variants[v].Key == key)
                        return variants[v];
                }
            }
            return null;
        }

        private static void AddVariant(AlasKind kind, WeaponMount template, int count)
        {
            string key = count > 1 ? kind.Key + "_x2" : kind.Key;
            string label = SelectionName(kind.DisplayName, count);
            GameObject rack;
            if (count > 1 && kind.Variants.Count > 0)
            {
                rack = kind.Variants[0].Mount.prefab;
            }
            else
            {
                rack = UnityEngine.Object.Instantiate(template.prefab, _holder.transform);
                rack.name = key;
                var weapons = rack.GetComponentsInChildren<Weapon>(true);
                var keep = weapons.Length > 0 ? weapons[0].gameObject : null;
                for (int i = 0; i < weapons.Length; i++)
                {
                    weapons[i].info = kind.Info;
                    if (i == 0)
                        continue;
                    var extra = weapons[i].gameObject;
                    if (extra == null || extra == rack || extra == keep)
                        continue;
                    if (keep != null && keep.transform.IsChildOf(extra.transform))
                        continue;
                    UnityEngine.Object.DestroyImmediate(extra);
                }
            }

            var info = kind.Info;
            if (count > 1)
            {
                info = ScriptableObject.CreateInstance<WeaponInfo>();
                CopyMembers(kind.Info, info);
                info.weaponName = label;
                info.shortName = label;
                info.name = key;
            }

            var mount = ScriptableObject.CreateInstance<WeaponMount>();
            CopyMembers(template, mount);
            mount.jsonKey = key;
            mount.mountName = label;
            mount.info = info;
            mount.ammo = 1;
            mount.prefab = rack;
            mount.name = key;

            if (Encyclopedia.WeaponLookup.ContainsKey(key))
                Encyclopedia.WeaponLookup[key] = mount;
            else
                Encyclopedia.WeaponLookup.Add(key, mount);

            kind.Variants.Add(new AlasVariant
            {
                Key = key,
                Count = count,
                Mount = mount,
                Kind = kind,
                Info = info
            });
        }

        private static void InjectAll()
        {
            if (Encyclopedia.Lookup != null)
            {
                foreach (var def in Encyclopedia.Lookup.Values)
                {
                    if (def == null || def.unitPrefab == null)
                        continue;
                    Inject(def.unitPrefab.GetComponentInChildren<WeaponManager>(true));
                }
            }

            var live = UnityEngine.Object.FindObjectsOfType<WeaponManager>();
            for (int i = 0; i < live.Length; i++)
                Inject(live[i]);
        }

        private static void Inject(WeaponManager manager)
        {
            if (manager == null || manager.hardpointSets == null)
                return;
            for (int i = 0; i < manager.hardpointSets.Length; i++)
            {
                var set = manager.hardpointSets[i];
                if (set?.weaponOptions == null || !HasPiledriver(set))
                    continue;
                for (int k = 0; k < Kinds.Count; k++)
                {
                    var variants = Kinds[k].Variants;
                    var paired = PairedPylon(set);
                    for (int v = 0; v < variants.Count; v++)
                    {
                        var variant = variants[v];
                        if ((variant.Count > 1) != paired)
                            continue;
                        if (!set.weaponOptions.Contains(variant.Mount))
                            set.weaponOptions.Add(variant.Mount);
                    }
                }
            }
        }

        private static bool IsPiledriver(WeaponMount mount)
        {
            if (mount == null || string.IsNullOrEmpty(mount.jsonKey))
                return false;
            for (int i = 0; i < PiledriverKeys.Length; i++)
            {
                if (mount.jsonKey == PiledriverKeys[i])
                    return true;
            }
            return false;
        }

        private static bool PairedPylon(HardpointSet set)
        {
            if (set == null || set.hardpoints == null || set.hardpoints.Count < 2)
                return false;
            var name = set.name;
            if (string.IsNullOrEmpty(name))
                return false;
            if (name.IndexOf("bay", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return name.IndexOf("pylon", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool HasPiledriver(HardpointSet set)
        {
            for (int i = 0; i < set.weaponOptions.Count; i++)
            {
                var option = set.weaponOptions[i];
                if (option == null)
                    continue;
                if (IsPiledriver(option))
                    return true;
            }
            return false;
        }

        private static void CopyMembers(object from, object to)
        {
            var flags = BindingFlags.Instance | BindingFlags.Public;
            var fields = from.GetType().GetFields(flags);
            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                if (field.IsStatic || field.IsInitOnly)
                    continue;
                field.SetValue(to, field.GetValue(from));
            }
        }
    }
}
