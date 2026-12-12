using System;
using System.Collections.Generic;
using System.Reflection;
using Mirage;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace Alas
{
    internal sealed class AlasEmpLock : MonoBehaviour
    {
    }

    internal sealed class AlasSatellite : MonoBehaviour
    {
        private static readonly List<AlasSatellite> Active = new List<AlasSatellite>();
        private static readonly FieldInfo BlastYield = typeof(Missile).GetField("blastYield", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo PierceDamage = typeof(Missile).GetField("pierceDamage", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo MotorsField = typeof(Missile).GetField("motors", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo SeekerField = typeof(Missile).GetField("seeker", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo UnitCommandField = typeof(Missile).GetField("unitCommand", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo BehaviourCache = typeof(NetworkIdentity).GetField("_networkBehavioursCache", BindingFlags.Instance | BindingFlags.NonPublic);

        public bool AllowDestroy;
        public bool Holding { get; private set; }

        private Missile _missile;
        private AlasKind _kind;
        private bool _server;
        private bool _boosted;
        private float _peakAlt;
        private float _expireAt;
        private float _nextEffects;
        private float _nextScan;
        private GlobalPosition _hold;
        private bool _hasHold;
        private GameObject _circle;

        public static void Ensure(Missile missile, string unitName)
        {
            if (missile == null)
                return;
            var kind = AlasCatalog.ByDisplay(unitName);
            if (kind == null)
                return;
            var sat = missile.GetComponent<AlasSatellite>();
            if (sat == null)
                sat = missile.gameObject.AddComponent<AlasSatellite>();
            sat.Setup(kind);
        }

        public static bool JamDeployed { get; private set; }
        public static bool EmpDeployed { get; private set; }

        public static bool IsJammed(Aircraft aircraft)
        {
            if (!JamDeployed || aircraft == null)
                return false;
            var point = Flat(aircraft);
            for (int i = 0; i < Active.Count; i++)
            {
                var sat = Active[i];
                if (sat == null || !sat.Holding || sat._missile == null || sat._kind == null || sat._kind.Role != AlasRole.Jammer)
                    continue;
                if (Inside(Flat(sat._missile), point, sat._kind.RadiusMeters))
                    return true;
            }
            return false;
        }

        public static bool IsEmp(Aircraft aircraft)
        {
            return aircraft != null && aircraft.GetComponent<AlasEmpLock>() != null;
        }

        private void Setup(AlasKind kind)
        {
            _kind = kind;
            if (_missile == null)
                _missile = GetComponent<Missile>();
            _server = _missile != null && _missile.IsServer;
            if (!_server || _boosted || _missile == null)
                return;
            _boosted = true;
            SilenceWarhead();
            BoostMotors(Mathf.Max(1f, AlasPlugin.ApogeeBoost.Value));
        }

        private void BoostMotors(float boost)
        {
            int count = 0;
            EachMotor(motor =>
            {
                count++;
                Scale(motor, "thrust", boost);
            });
            if (count == 0)
                AlasPlugin.Log.LogWarning(_kind.DisplayName + " found no motors to boost.");
            else
                AlasPlugin.Log.LogInfo(_kind.DisplayName + " motors boosted x" + boost.ToString("0.##") + ".");
        }

        private void EachMotor(Action<object> action)
        {
            if (MotorsField == null || _missile == null || action == null)
                return;
            if (!(MotorsField.GetValue(_missile) is Array motors))
                return;
            foreach (var motor in motors)
            {
                if (motor != null)
                    action(motor);
            }
        }

        private static FieldInfo Field(object motor, string fieldName)
        {
            return motor.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        private static void Scale(object motor, string fieldName, float boost)
        {
            var field = Field(motor, fieldName);
            if (field == null || field.FieldType != typeof(float))
                return;
            field.SetValue(motor, (float)field.GetValue(motor) * boost);
        }

        private static void StopMotor(object motor)
        {
            var burnout = motor.GetType().GetMethod("Burnout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (burnout != null)
                burnout.Invoke(motor, new object[] { true });
            var fuel = Field(motor, "fuelMass");
            if (fuel != null && fuel.FieldType == typeof(float))
                fuel.SetValue(motor, 0f);
        }

        private void SilenceWarhead()
        {
            if (BlastYield != null && BlastYield.FieldType == typeof(float))
                BlastYield.SetValue(_missile, 0f);
            if (PierceDamage != null && PierceDamage.FieldType == typeof(float))
                PierceDamage.SetValue(_missile, 0f);
        }

        private void OnEnable()
        {
            if (!Active.Contains(this))
                Active.Add(this);
        }

        private void OnDisable()
        {
            if (_circle != null)
                Destroy(_circle);
            EndZone();
        }

        private void EndZone()
        {
            if (!Active.Remove(this))
                return;
            if (Holding)
                NoteDeployed();
            if (_kind != null && _kind.Role == AlasRole.Emp)
                RefreshEmpZones();
        }

        private static void NoteDeployed()
        {
            EmpDeployed = CountDeployed(AlasRole.Emp) > 0;
            JamDeployed = CountDeployed(AlasRole.Jammer) > 0;
        }

        private static int CountDeployed(AlasRole role)
        {
            int count = 0;
            for (int i = 0; i < Active.Count; i++)
            {
                var sat = Active[i];
                if (sat != null && sat.Holding && sat._kind != null && sat._kind.Role == role)
                    count++;
            }
            return count;
        }

        private void Update()
        {
            if (_missile == null || _kind == null)
                return;
            if (_missile.disabled)
            {
                if (_circle != null)
                    Destroy(_circle);
                EndZone();
                return;
            }

            if (!Holding)
            {
                WatchForApogee();
                NoticeParked();
            }
            else
                UpdateCircle();

            if (Holding && Time.unscaledTime >= _nextEffects && (_kind.Role == AlasRole.Emp || _kind.Role == AlasRole.Jammer))
            {
                _nextEffects = Time.unscaledTime + 0.5f;
                if (_kind.Role == AlasRole.Emp)
                    RefreshEmpZones();
                else if (_server)
                    JamAircraft();
            }

            if (!_server || !Holding)
                return;

            if (Time.realtimeSinceStartup >= _expireAt)
            {
                _missile.DisableUnit();
                return;
            }

            if (Time.unscaledTime >= _nextScan)
            {
                _nextScan = Time.unscaledTime + 3f;
                if (_kind.Role == AlasRole.Scanner)
                    Scan();
            }
        }

        private const float OperatingAltitude = 91440f;
        private const float HoldFloor = 45720f;
        private const float OverheadMeters = 2000f;
        private Vector3 _station;
        private bool _hasStation;
        private bool _targetChecked;
        private bool _seekerCut;
        private bool _mapReady;
        private bool _parkArmed;
        private Vector3 _parkAnchor;
        private float _parkSince;

        public void SetMapPoint(GlobalPosition point)
        {
            if (_missile == null || Holding)
                return;
            var global = point.AsVector3();
            var station = new Vector3(global.x, 0f, global.z);
            bool changed = !_hasStation || (station - _station).sqrMagnitude > 1f;
            _station = station;
            _hasStation = true;
            _targetChecked = true;
            if (changed && _server && _kind != null)
                AlasPlugin.Log.LogInfo(_kind.DisplayName + " map point set.");
        }

        public void AttachCommand()
        {
            if (_mapReady || _missile == null)
                return;
            _mapReady = true;
            var command = _missile.GetComponent<UnitCommand>();
            if (command == null)
                command = _missile.gameObject.AddComponent<UnitCommand>();
            if (UnitCommandField != null && UnitCommandField.GetValue(_missile) == null)
                UnitCommandField.SetValue(_missile, command);
            var identity = _missile.GetComponent<NetworkIdentity>();
            if (identity != null && BehaviourCache != null)
                BehaviourCache.SetValue(identity, null);
        }

        public void Guide()
        {
            if (_missile == null || Holding || !_server)
                return;
            if (!LockedTarget(out var station))
                return;

            var here = _missile.GlobalPosition().AsVector3();
            float dx = station.x - here.x;
            float dz = station.z - here.z;
            if (here.y >= HoldFloor && dx * dx + dz * dz <= OverheadMeters * OverheadMeters)
            {
                BeginHold();
                return;
            }
            float targetY = here.y < OperatingAltitude ? OperatingAltitude : here.y;
            var to = new Vector3(dx, targetY - here.y, dz);
            var body = _missile.rb;
            bool behind = body != null && body.velocity.sqrMagnitude > 100f && Vector3.Dot(to, body.velocity) <= 0f;
            if (behind)
            {
                if (_seekerCut)
                    _missile.SetAimpoint(_missile.GlobalPosition() + _missile.transform.forward * 300f, Vector3.zero);
                return;
            }

            CutSeeker();
            _missile.SetAimpoint(_missile.GlobalPosition() + to, Vector3.zero);
        }

        private void WatchForApogee()
        {
            if (LockedTarget(out var station))
            {
                var here = _missile.GlobalPosition().AsVector3();
                float dx = here.x - station.x;
                float dz = here.z - station.z;
                if (here.y >= HoldFloor && dx * dx + dz * dz <= OverheadMeters * OverheadMeters)
                {
                    BeginHold();
                    return;
                }
            }
            float alt = _missile.GlobalPosition().y;
            if (alt > _peakAlt)
                _peakAlt = alt;
            if (_missile.timeSinceSpawn <= 10f || _peakAlt <= 20000f || alt > _peakAlt - 5f)
                return;
            var body = _missile.rb;
            if (body != null && body.velocity.y > 1f && alt > _peakAlt - 40f)
                return;
            BeginHold();
        }

        private void NoticeParked()
        {
            if (_server || _hasStation || _missile == null)
                return;
            var here = _missile.GlobalPosition().AsVector3();
            if (here.y < HoldFloor)
            {
                _parkArmed = false;
                return;
            }
            if (!_parkArmed || (here - _parkAnchor).sqrMagnitude > 80f * 80f)
            {
                _parkAnchor = here;
                _parkSince = Time.unscaledTime;
                _parkArmed = true;
                return;
            }
            if (Time.unscaledTime - _parkSince >= 1f)
                BeginHold();
        }

        private bool LockedTarget(out Vector3 station)
        {
            station = _station;
            if (_targetChecked)
                return _hasStation;
            if (_missile.timeSinceSpawn > 2f)
            {
                _targetChecked = true;
                return _hasStation;
            }
            if (!UnitRegistry.TryGetUnit(_missile.targetID, out var unit) || unit == null || unit.disabled || unit == _missile.owner)
                return false;
            var global = unit.GlobalPosition().AsVector3();
            _station = new Vector3(global.x, 0f, global.z);
            _hasStation = true;
            _targetChecked = true;
            station = _station;
            return true;
        }

        private void CutSeeker()
        {
            if (_seekerCut)
                return;
            _seekerCut = true;
            var seekers = GetComponentsInChildren<MissileSeeker>(true);
            for (int i = 0; i < seekers.Length; i++)
                seekers[i].enabled = false;
            if (SeekerField != null)
                SeekerField.SetValue(_missile, null);
        }

        private void BeginHold()
        {
            if (Holding)
                return;
            Holding = true;
            NoteDeployed();
            _expireAt = Time.realtimeSinceStartup + AlasPlugin.LifetimeSeconds;
            if (!_server)
                return;

            var seekers = GetComponentsInChildren<MissileSeeker>(true);
            for (int i = 0; i < seekers.Length; i++)
                seekers[i].enabled = false;
            if (SeekerField != null)
                SeekerField.SetValue(_missile, null);
            EachMotor(StopMotor);

            _hold = _missile.GlobalPosition();
            _hasHold = true;
            var body = _missile.rb;
            if (body != null)
            {
                body.useGravity = false;
                body.velocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
                body.constraints = RigidbodyConstraints.FreezeAll;
            }
            Pin();
            float feet = _missile.GlobalPosition().y * 3.2808399f;
            AlasPlugin.Log.LogInfo(_kind.DisplayName + " holding at " + Mathf.RoundToInt(feet) + " ft.");
        }

        public void Pin()
        {
            if (!_hasHold || _missile == null)
                return;
            var parked = _hold.ToLocalPosition();
            var body = _missile.rb;
            if (body != null)
            {
                bool still = (body.position - parked).sqrMagnitude < 0.25f && body.velocity.sqrMagnitude < 0.01f;
                if (still && body.constraints == RigidbodyConstraints.FreezeAll && !body.useGravity)
                    return;
                body.position = parked;
                body.useGravity = false;
                body.velocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
                body.constraints = RigidbodyConstraints.FreezeAll;
            }
            if ((_missile.transform.position - parked).sqrMagnitude >= 0.25f)
                _missile.transform.position = parked;
        }

        private bool _circleFailed;
        private float _circleDiameter;
        private Vector3 _circleAt;
        private bool _circlePlaced;

        private void UpdateCircle()
        {
            if (_circleFailed)
                return;
            Vector3 global = _missile.GlobalPosition().AsVector3();
            if (_circlePlaced)
            {
                float dx = global.x - _circleAt.x;
                float dz = global.z - _circleAt.z;
                if (dx * dx + dz * dz < 4f)
                    return;
            }
            DynamicMap map;
            try
            {
                map = SceneSingleton<DynamicMap>.i;
            }
            catch
            {
                return;
            }
            if (map == null || GameAssets.i == null || GameAssets.i.exclusionZoneDisplay == null)
                return;
            var layer = IconLayer(map);
            if (layer == null)
                return;
            if (_circle == null)
            {
                try
                {
                    _circle = UnityEngine.Object.Instantiate(GameAssets.i.exclusionZoneDisplay, layer);
                    _circle.name = _kind.DisplayName;
                    Tint(_circle, _kind.Color);
                    _circleDiameter = UnscaledDiameter(_circle);
                }
                catch (Exception ex)
                {
                    _circleFailed = true;
                    AlasPlugin.Log.LogWarning("Could not draw the " + _kind.DisplayName + " circle: " + ex.Message);
                    return;
                }
            }
            else if (_circle.transform.parent != layer)
            {
                _circle.transform.SetParent(layer, false);
            }

            float factor = map.mapDisplayFactor;
            _circle.transform.localPosition = new Vector3(global.x, global.z, 0f) * factor;
            float diameter = _circleDiameter > 0.01f ? _circleDiameter : 1f;
            float radius = _kind.RadiusMeters * factor;
            _circle.transform.localScale = Vector3.one * (radius * 2f / diameter);
            _circleAt = global;
            _circlePlaced = true;
        }

        private static float UnscaledDiameter(GameObject circle)
        {
            float width = 0f;
            var rects = circle.GetComponentsInChildren<RectTransform>(true);
            for (int i = 0; i < rects.Length; i++)
            {
                var rect = rects[i];
                float w = rect.sizeDelta.x;
                if (w <= 0.01f)
                    w = rect.rect.width;
                if (w <= 0.01f)
                    continue;
                float rel = 1f;
                for (var t = rect.transform; t != null && t != circle.transform; t = t.parent)
                    rel *= Mathf.Abs(t.localScale.x);
                width = Mathf.Max(width, w * rel);
            }
            if (width > 0.01f)
                return width;
            var sprites = circle.GetComponentsInChildren<SpriteRenderer>(true);
            for (int i = 0; i < sprites.Length; i++)
            {
                if (sprites[i].sprite == null)
                    continue;
                float w = sprites[i].sprite.bounds.size.x;
                float rel = 1f;
                for (var t = sprites[i].transform; t != null && t != circle.transform; t = t.parent)
                    rel *= Mathf.Abs(t.localScale.x);
                width = Mathf.Max(width, w * rel);
            }
            return width > 0.01f ? width : 1f;
        }

        private static Transform IconLayer(DynamicMap map)
        {
            var field = typeof(DynamicMap).GetField("iconLayer");
            var value = field != null ? field.GetValue(map) : null;
            if (value is Transform transform)
                return transform;
            if (value is Component component)
                return component.transform;
            if (value is GameObject go)
                return go.transform;
            return null;
        }

        private static void Tint(GameObject circle, Color color)
        {
            var graphics = circle.GetComponentsInChildren<Graphic>(true);
            for (int i = 0; i < graphics.Length; i++)
                graphics[i].color = color;
            var sprites = circle.GetComponentsInChildren<SpriteRenderer>(true);
            for (int i = 0; i < sprites.Length; i++)
                sprites[i].color = color;
        }

        private readonly Dictionary<PersistentID, Vector3> _spotted = new Dictionary<PersistentID, Vector3>();

        private void Scan()
        {
            var hq = _missile.NetworkHQ;
            if (hq == null && _missile.owner != null)
                hq = _missile.owner.NetworkHQ;
            if (hq == null)
                return;
            var origin = Flat(_missile);
            var units = UnitRegistry.allUnits;
            if (units == null)
                return;
            for (int i = 0; i < units.Count; i++)
            {
                var unit = units[i];
                if (unit == null || unit == _missile || unit.disabled || unit.NetworkHQ == hq)
                    continue;
                var flat = Flat(unit);
                if (!Inside(origin, flat, _kind.RadiusMeters))
                    continue;
                var id = unit.persistentID;
                if (_spotted.TryGetValue(id, out var previous))
                {
                    float mx = flat.x - previous.x;
                    float mz = flat.z - previous.z;
                    if (mx * mx + mz * mz < 400f * 400f)
                        continue;
                }
                _spotted[id] = flat;
                hq.RpcUpdateTrackingInfo(id);
            }
        }

        private static readonly FieldInfo JamAccumulation = typeof(Radar).GetField("jamAccumulation", BindingFlags.Instance | BindingFlags.NonPublic);

        private static void RefreshEmpZones()
        {
            var aircraft = UnitRegistry.allAircraft;
            if (aircraft == null)
                return;
            for (int i = 0; i < aircraft.Count; i++)
            {
                var unit = aircraft[i];
                if (unit == null)
                    continue;
                var inside = InsideRole(AlasRole.Emp, Flat(unit));
                var held = unit.GetComponent<AlasEmpLock>();
                if (inside)
                {
                    if (held == null)
                    {
                        unit.gameObject.AddComponent<AlasEmpLock>();
                        AlasBlueScreen.Apply(unit);
                    }
                    if (unit.IsServer)
                        unit.NetworkIgnition = false;
                    DisarmRadar(unit);
                    SuppressFlightAssist(unit);
                }
                else
                {
                    if (held != null)
                    {
                        if (unit.IsServer)
                            unit.NetworkIgnition = true;
                        UnityEngine.Object.Destroy(held);
                    }
                    AlasBlueScreen.Clear(unit);
                }
            }
        }

        private static void SuppressFlightAssist(Aircraft unit)
        {
            if (unit == null || !unit.flightAssist)
                return;
            var filter = unit.GetControlsFilter();
            if (filter == null || !filter.HasFlightAssist())
                return;
            unit.SetFlightAssist(false);
        }

        private static void DisarmRadar(Aircraft unit)
        {
            if (unit.radar != null)
                unit.radar.activated = false;
            var radars = unit.GetComponentsInChildren<Radar>(true);
            for (int i = 0; i < radars.Length; i++)
            {
                radars[i].activated = false;
                if (JamAccumulation != null)
                    JamAccumulation.SetValue(radars[i], 1f);
            }
        }

        private readonly Dictionary<int, float> _jammedAt = new Dictionary<int, float>();

        private void JamAircraft()
        {
            var origin = Flat(_missile);
            var now = Time.unscaledTime;
            var aircraft = UnitRegistry.allAircraft;
            if (aircraft == null)
                return;
            for (int i = 0; i < aircraft.Count; i++)
            {
                var unit = aircraft[i];
                if (unit == null || unit.disabled)
                    continue;
                if (!Inside(origin, Flat(unit), _kind.RadiusMeters))
                    continue;
                int id = unit.GetInstanceID();
                if (_jammedAt.TryGetValue(id, out var when) && now - when < 4f)
                    continue;
                _jammedAt[id] = now;
                unit.Jam(new Unit.JamEventArgs
                {
                    jamAmount = 1f,
                    jammingUnit = _missile
                });
            }
        }

        private static bool InsideRole(AlasRole role, Vector3 point)
        {
            for (int i = 0; i < Active.Count; i++)
            {
                var sat = Active[i];
                if (sat == null || !sat.Holding || sat._missile == null || sat._kind == null || sat._kind.Role != role)
                    continue;
                if (Inside(Flat(sat._missile), point, sat._kind.RadiusMeters))
                    return true;
            }
            return false;
        }

        private static Vector3 Flat(Unit unit)
        {
            var global = unit.GlobalPosition().AsVector3();
            return new Vector3(global.x, 0f, global.z);
        }

        private static bool Inside(Vector3 origin, Vector3 point, float radius)
        {
            float dx = origin.x - point.x;
            float dz = origin.z - point.z;
            return dx * dx + dz * dz <= radius * radius;
        }
    }

    [DefaultExecutionOrder(32000)]
    internal sealed class AlasBlueScreen : MonoBehaviour
    {
        private static readonly FieldInfo TacScreenRenderer = typeof(Cockpit).GetField("tacScreenRender", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo TargetScreenRenderer = typeof(TargetCam).GetField("targetScreenRenderer", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo TacCam = typeof(TacScreen).GetField("cam", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo TacFeed = typeof(TacScreen).GetField("renderTexture", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo TacCanvas = typeof(TacScreen).GetField("canvas", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo TargetView = typeof(TargetCam).GetField("cam", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo TargetUi = typeof(TargetCam).GetField("UICam", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly Color Blue = new Color(0.05f, 0.28f, 0.95f, 1f);
        private static readonly List<AlasBlueScreen> Live = new List<AlasBlueScreen>();
        private static Texture _picture;

        private struct Saved
        {
            public Renderer Renderer;
            public Material[] Material;
            public bool Whole;
        }

        private struct SavedCamera
        {
            public Camera Camera;
            public CameraClearFlags Flags;
            public Color Background;
            public int Mask;
        }

        private struct SavedCanvas
        {
            public Canvas Canvas;
            public bool Enabled;
        }

        private struct SavedImage
        {
            public RawImage Image;
            public Texture Texture;
            public Color Color;
        }

        private readonly List<Saved> _saved = new List<Saved>();
        private readonly List<SavedCamera> _cameras = new List<SavedCamera>();
        private readonly List<SavedCanvas> _canvases = new List<SavedCanvas>();
        private readonly List<SavedImage> _images = new List<SavedImage>();
        private bool _on;
        private bool _reported;

        public static void Apply(Aircraft aircraft)
        {
            if (aircraft == null)
                return;
            var screen = aircraft.GetComponent<AlasBlueScreen>();
            if (screen == null)
                screen = aircraft.gameObject.AddComponent<AlasBlueScreen>();
            screen._on = true;
            screen.Paint();
        }

        public static void Clear(Aircraft aircraft)
        {
            if (aircraft == null)
                return;
            var screen = aircraft.GetComponent<AlasBlueScreen>();
            if (screen == null)
                return;
            screen._on = false;
            screen.Restore();
            Destroy(screen);
        }

        private void OnEnable()
        {
            if (!Live.Contains(this))
                Live.Add(this);
        }

        private void OnDisable()
        {
            Live.Remove(this);
        }

        private float _nextPaint;

        private void LateUpdate()
        {
            if (!_on || Time.unscaledTime < _nextPaint)
                return;
            _nextPaint = Time.unscaledTime + 2f;
            Reapply();
        }

        private void Paint()
        {
            var aircraft = GetComponent<Aircraft>();
            if (aircraft != null)
            {
                if (aircraft.targetCam != null)
                    Consider(RendererOf(TargetScreenRenderer, aircraft.targetCam), true);
                if (aircraft.cockpit != null)
                {
                    var pit = aircraft.cockpit.GetComponent<Cockpit>();
                    if (pit == null)
                        pit = aircraft.cockpit.GetComponentInChildren<Cockpit>(true);
                    Consider(RendererOf(TacScreenRenderer, pit), true);
                }
            }
            var renderers = GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
                Consider(renderers[i], false);
            var cockpits = GetComponentsInChildren<Cockpit>(true);
            for (int i = 0; i < cockpits.Length; i++)
                Consider(RendererOf(TacScreenRenderer, cockpits[i]), true);
            var targets = GetComponentsInChildren<TargetCam>(true);
            for (int i = 0; i < targets.Length; i++)
                Consider(RendererOf(TargetScreenRenderer, targets[i]), true);

            var bsod = BsodMaterial();
            var monitors = 0;
            for (int i = 0; i < _saved.Count; i++)
            {
                var renderer = _saved[i].Renderer;
                if (renderer == null || bsod == null)
                    continue;
                var original = _saved[i].Material;
                var slots = renderer.materials;
                if (slots == null || slots.Length == 0)
                    continue;
                var whole = _saved[i].Whole;
                var changed = false;
                for (int s = 0; s < slots.Length; s++)
                {
                    var source = original != null && original.Length > s ? original[s] : null;
                    if (!whole && !IsScreenMaterial(source) && !IsScreenMaterial(slots[s]))
                        continue;
                    if (!IsBsod(slots[s], bsod))
                    {
                        slots[s] = bsod;
                        changed = true;
                    }
                    monitors++;
                }
                if (changed)
                    renderer.materials = slots;
                renderer.SetPropertyBlock(null);
            }
            var images = GetComponentsInChildren<RawImage>(true);
            for (int i = 0; i < images.Length; i++)
            {
                if (PaintImage(images[i]))
                    monitors++;
            }
            if (!_reported)
            {
                _reported = true;
                var who = aircraft != null ? aircraft.unitName : name;
                AlasPlugin.Log.LogInfo("Skybreaker monitors on " + who + ": " + monitors + ".");
            }
            _nextPaint = Time.unscaledTime + 2f;
        }

        private void Reapply()
        {
            var bsod = BsodMaterial();
            if (bsod == null)
                return;
            for (int i = 0; i < _saved.Count; i++)
            {
                var renderer = _saved[i].Renderer;
                if (renderer == null)
                    continue;
                var slots = renderer.sharedMaterials;
                if (slots == null || slots.Length == 0)
                    continue;
                var whole = _saved[i].Whole;
                Material[] copy = null;
                for (int s = 0; s < slots.Length; s++)
                {
                    if (!whole && !IsScreenMaterial(slots[s]))
                        continue;
                    if (IsBsod(slots[s], bsod))
                        continue;
                    if (copy == null)
                        copy = (Material[])slots.Clone();
                    copy[s] = bsod;
                }
                if (copy != null)
                    renderer.sharedMaterials = copy;
            }
            for (int i = 0; i < _images.Count; i++)
            {
                var image = _images[i].Image;
                if (image == null)
                    continue;
                image.texture = Picture();
                image.color = Color.white;
            }
        }

        private bool PaintImage(RawImage image)
        {
            if (image == null)
                return false;
            if (!(image.texture is RenderTexture) && !NameHasScreen(image.gameObject.name))
                return false;
            for (int i = 0; i < _images.Count; i++)
            {
                if (_images[i].Image != image)
                    continue;
                image.texture = Picture();
                image.color = Color.white;
                return true;
            }
            _images.Add(new SavedImage { Image = image, Texture = image.texture, Color = image.color });
            image.texture = Picture();
            image.color = Color.white;
            return true;
        }

        private static Material BsodMaterial()
        {
            if (GameAssets.i != null && GameAssets.i.BSOD != null)
                return GameAssets.i.BSOD;
            return null;
        }

        private static bool IsBsod(Material material, Material bsod)
        {
            if (material == null || bsod == null)
                return false;
            if (material == bsod)
                return true;
            var name = material.name;
            return name == bsod.name || name.StartsWith(bsod.name + " ", StringComparison.Ordinal);
        }

        private static Texture Picture()
        {
            if (_picture != null)
                return _picture;
            if (GameAssets.i != null && GameAssets.i.BSOD != null)
            {
                var existing = GameAssets.i.BSOD.mainTexture;
                if (existing == null && GameAssets.i.BSOD.HasProperty("_BaseMap"))
                    existing = GameAssets.i.BSOD.GetTexture("_BaseMap");
                if (existing == null && GameAssets.i.BSOD.HasProperty("_EmissionMap"))
                    existing = GameAssets.i.BSOD.GetTexture("_EmissionMap");
                if (existing != null)
                {
                    _picture = existing;
                    return _picture;
                }
            }
            var made = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var fill = new Color[16];
            for (int i = 0; i < fill.Length; i++)
                fill[i] = Blue;
            made.SetPixels(fill);
            made.Apply();
            _picture = made;
            return _picture;
        }

        private static Camera FieldCamera(FieldInfo field, Component owner)
        {
            if (field == null || owner == null)
                return null;
            return field.GetValue(owner) as Camera;
        }

        private static Canvas FieldCanvas(FieldInfo field, Component owner)
        {
            if (field == null || owner == null)
                return null;
            return field.GetValue(owner) as Canvas;
        }

        private void Blank(Camera camera)
        {
            if (camera == null)
                return;
            for (int i = 0; i < _cameras.Count; i++)
            {
                if (_cameras[i].Camera == camera)
                {
                    camera.clearFlags = CameraClearFlags.SolidColor;
                    camera.backgroundColor = Blue;
                    camera.cullingMask = 0;
                    camera.enabled = true;
                    return;
                }
            }
            _cameras.Add(new SavedCamera
            {
                Camera = camera,
                Flags = camera.clearFlags,
                Background = camera.backgroundColor,
                Mask = camera.cullingMask
            });
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Blue;
            camera.cullingMask = 0;
            camera.enabled = true;
        }

        private void HideCanvas(Canvas canvas)
        {
            if (canvas == null)
                return;
            for (int i = 0; i < _canvases.Count; i++)
            {
                if (_canvases[i].Canvas == canvas)
                {
                    canvas.enabled = false;
                    return;
                }
            }
            _canvases.Add(new SavedCanvas { Canvas = canvas, Enabled = canvas.enabled });
            canvas.enabled = false;
        }

        private void Consider(Renderer renderer, bool whole)
        {
            if (renderer == null)
                return;
            for (int i = 0; i < _saved.Count; i++)
            {
                if (_saved[i].Renderer != renderer)
                    continue;
                if (whole && !_saved[i].Whole)
                {
                    var existing = _saved[i];
                    existing.Whole = true;
                    _saved[i] = existing;
                }
                return;
            }
            var source = renderer.sharedMaterials;
            bool screen = whole || NameHasScreen(renderer.gameObject.name);
            if (!screen && source != null)
            {
                for (int i = 0; i < source.Length; i++)
                {
                    if (IsScreenMaterial(source[i]))
                    {
                        screen = true;
                        break;
                    }
                }
            }
            if (!screen)
            {
                var live = renderer.materials;
                if (live != null)
                {
                    for (int i = 0; i < live.Length; i++)
                    {
                        if (!IsScreenMaterial(live[i]))
                            continue;
                        screen = true;
                        break;
                    }
                }
            }
            if (!screen)
                return;
            var copy = source == null ? new Material[0] : (Material[])source.Clone();
            _saved.Add(new Saved { Renderer = renderer, Material = copy, Whole = whole || NameHasScreen(renderer.gameObject.name) });
        }

        private static bool NameHasScreen(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            return name.IndexOf("screen", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("mfd", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("monitor", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("display", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("crt", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsScreenMaterial(Material material)
        {
            if (material == null)
                return false;
            if (NameHasScreen(material.name) || SamplesPicture(material))
                return true;
            return false;
        }

        private static bool SamplesPicture(Material material)
        {
            if (material == null)
                return false;
            if (TextureOf(material, "_EmissionMap") is RenderTexture
                || TextureOf(material, "_BaseMap") is RenderTexture
                || TextureOf(material, "_MainTex") is RenderTexture)
                return true;
            var shader = material.shader;
            if (shader == null)
                return false;
            int count = shader.GetPropertyCount();
            for (int i = 0; i < count; i++)
            {
                if (shader.GetPropertyType(i) != ShaderPropertyType.Texture)
                    continue;
                if (material.GetTexture(shader.GetPropertyName(i)) is RenderTexture)
                    return true;
            }
            return false;
        }

        private static Texture TextureOf(Material material, string property)
        {
            if (material == null || !material.HasProperty(property))
                return null;
            return material.GetTexture(property);
        }

        private static Renderer RendererOf(FieldInfo field, Component owner)
        {
            if (field == null || owner == null)
                return null;
            return field.GetValue(owner) as Renderer;
        }

        private void Restore()
        {
            for (int i = 0; i < _saved.Count; i++)
            {
                if (_saved[i].Renderer == null || _saved[i].Material == null)
                    continue;
                _saved[i].Renderer.sharedMaterials = _saved[i].Material;
            }
            _saved.Clear();
            for (int i = 0; i < _cameras.Count; i++)
            {
                var camera = _cameras[i].Camera;
                if (camera == null)
                    continue;
                camera.clearFlags = _cameras[i].Flags;
                camera.backgroundColor = _cameras[i].Background;
                camera.cullingMask = _cameras[i].Mask;
            }
            _cameras.Clear();
            for (int i = 0; i < _canvases.Count; i++)
            {
                if (_canvases[i].Canvas != null)
                    _canvases[i].Canvas.enabled = _canvases[i].Enabled;
            }
            _canvases.Clear();
            for (int i = 0; i < _images.Count; i++)
            {
                var image = _images[i].Image;
                if (image == null)
                    continue;
                image.texture = _images[i].Texture;
                image.color = _images[i].Color;
            }
            _images.Clear();
        }
    }
}
