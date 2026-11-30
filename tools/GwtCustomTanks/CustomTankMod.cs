using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace GwtCustomTanks
{
    public static class CustomTankMod
    {
        public const int Tet100VehicleId = 211;
        public const int DonorVehicleId  = 149; // Obj279 (USSR Tier X heavy)
        public const int Tet100HullId    = 295;
        public const int DonorHullId     = 216;
        public const int Tet100ChassisId = 360;
        public const int DonorChassisId  = 274;
        public const int Tet100TurretId  = 335;
        public const int DonorTurretId   = 241;
        public const int Tet100GunId     = 385;
        public const int DonorGunId      = 276;
        public const int Tet100Shell1Id  = 911; // 130mm AP (700 dmg)
        public const int Tet100Shell2Id  = 912; // 130mm APCR (700 dmg)
        public const int Tet100Shell3Id  = 913; // 130mm HE (700 dmg)
        public const int DonorShell1Id   = 512;
        public const int DonorShell2Id   = 811;
        public const int DonorShell3Id   = 514;
        public const int Tet100TechId    = 211;
        public const int DonorTechId     = 132;
        public const int Tet100ResId     = 4700;
        public const int DonorResId      = 3286;
        public const int Tet100IconId    = 9211;

        private sealed class MeshPack
        {
            public Vector3 HullOffset;
            public Vector3 TurretPivot;
            public Vector3 GunPivot;
            public Vector3 FirePoint;
            public Mesh[] Meshes;       // 0=Hull, 1=Turret, 2=Gun, 3=ChassisL, 4=ChassisR, 5=TrackL, 6=TrackR
            public Texture2D[] Textures; // 0=Hull, 1=Turret, 2=Gun, 3=Chassis, 4=Track
        }

        private static MeshPack _tet100Pack;
        private static Mesh _tet100MantletColliderMesh;
        private static bool _packLoadAttempted;
        private static bool _dictInjected;
        private static bool _voiceFallbackApplied;
        private static bool _engineAudioFallbackApplied;
        private static bool _hiddenMapsUnlocked;

        // ── 0. Standalone In-Game Menu & Discord RPC hooks (no external launcher needed) ──
        public static void OnServerInfoInitPlatform(ServerInfo info)
        {
            if (info == null) return;
            try
            {
                // Route Tank.exe startup into our in-game Offline / Radmin VPN selection menu
                // even when launched directly without command-line args or a launcher.
                info.inGameAuthorization = true;
                info.MailruAuthToken = string.Empty;
                InGameDiscordRpc.StartOnce();
                Debug.Log("[GwtCustomTanks] In-game Offline / Radmin VPN menu armed + Discord RPC started.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[GwtCustomTanks] OnServerInfoInitPlatform error: " + ex);
            }
        }

        public static void OnLoginUiSetInfo(LoginUI ui, bool isActive)
        {
            try
            {
                // Always keep legacy Chinese dev LoginUI fields hidden
                if (ui != null)
                {
                    if (ui.InputName != null) ui.InputName.gameObject.SetActive(false);
                    if (ui.InputPassword != null) ui.InputPassword.gameObject.SetActive(false);
                    if (ui.LoginIn != null) ui.LoginIn.gameObject.SetActive(false);
                    if (ui.NameSprite != null) ui.NameSprite.gameObject.SetActive(false);
                }

                if (isActive)
                {
                    try { UILoaing.CloseUiloading(); } catch { }
                    InGameConnectMenu.ShowMenu(GameManager.ServerInfo);
                }
                else
                {
                    InGameConnectMenu.HideMenu();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[GwtCustomTanks] OnLoginUiSetInfo error: " + ex);
            }
        }

        // ── 1. Map custom VehicleId -> donor AssetBundle VehicleId ────────────
        public static int MapAssetVehicleId(int vehicleId)
        {
            return vehicleId == Tet100VehicleId ? DonorVehicleId : vehicleId;
        }

        public static bool IsCustomTankMove(MoveSync moveSync)
        {
            return moveSync != null
                && moveSync.TankPlayerProxy != null
                && moveSync.TankPlayerProxy.TankData != null
                && moveSync.TankPlayerProxy.TankData.VehicleId == Tet100VehicleId;
        }

        // ── 2. Inject Russian localization strings for TET-100 ────────────────
        public static void EnsureDictionary(GameTableMgr mgr)
        {
            if (_dictInjected || mgr == null) return;
            try
            {
                var dic = GetPrivateField<Dictionary<string, Table_Dictionary_ch>>(mgr, "_dictionaryDic");
                if (dic == null || dic.Count == 0) return;
                _dictInjected = true;

                PutDict(dic, "t_vehicle_name_TET100", "ТЭТ-100");
                PutDict(dic, "t_vehicle_desc_TET100", "Советский сверхтяжёлый штурмовой танк X уровня с электротрансмиссией и 130-мм орудием С-26БМ.");
                PutDict(dic, "t_hull_name_TET100", "Корпус ТЭТ-100");
                PutDict(dic, "t_chassis_name_TET100", "ТЭТ-100 (Электротрансмиссия)");
                PutDict(dic, "t_turret_name_TET100", "Башня ТЭТ-100");
                PutDict(dic, "t_gun_name_TET100", "130 мм С-26БМ");
                Debug.Log("[GwtCustomTanks] Injected TET-100 dictionary entries.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[GwtCustomTanks] EnsureDictionary error: " + ex);
            }
        }

        private static void PutDict(Dictionary<string, Table_Dictionary_ch> dic, string key, string val)
        {
            dic[key] = new Table_Dictionary_ch { key = key, value = val };
        }

        // ── 3. Inject TET-100 into GameTableMgr tables as they load ───────────
        public static void OnTableLoaded(GameTableMgr mgr, string tableName)
        {
            if (mgr == null || string.IsNullOrEmpty(tableName)) return;
            try
            {
                if (tableName == "chassis")
                {
                    var dic = GetPrivateField<Dictionary<int, Table_Chassis>>(mgr, "_chassisDic");
                    Table_Chassis donor;
                    if (dic != null && !dic.ContainsKey(Tet100ChassisId) && dic.TryGetValue(DonorChassisId, out donor))
                    {
                        var c = CloneFields(donor);
                        c.id = Tet100ChassisId;
                        c.name = "t_chassis_name_TET100";
                        c.level = 10;
                        c.price = 205000;
                        c.weight = 28000;
                        c.load = 165000;
                        SetFieldIfExists(c, "rotate_center", 18f);
                        SetFieldIfExists(c, "rotate_speed", 18f);
                        dic[Tet100ChassisId] = c;
                    }
                }
                else if (tableName == "hull")
                {
                    var dic = GetPrivateField<Dictionary<int, Table_Hull>>(mgr, "_hullDic");
                    Table_Hull donor;
                    if (dic != null && !dic.ContainsKey(Tet100HullId) && dic.TryGetValue(DonorHullId, out donor))
                    {
                        var h = CloneFields(donor);
                        h.id = Tet100HullId;
                        h.level = 10;
                        h.weight = 92000;
                        h.hp_max = 2000;
                        h.hull_armor_1 = 250;
                        h.hull_armor_2 = 150;
                        h.hull_armor_3 = 200;
                        dic[Tet100HullId] = h;
                    }
                }
                else if (tableName == "turret")
                {
                    var dic = GetPrivateField<Dictionary<int, Table_Turret>>(mgr, "_turretDic");
                    Table_Turret donor;
                    if (dic != null && !dic.ContainsKey(Tet100TurretId) && dic.TryGetValue(DonorTurretId, out donor))
                    {
                        var t = CloneFields(donor);
                        t.id = Tet100TurretId;
                        t.name = "t_turret_name_TET100";
                        t.level = 10;
                        t.price = 195000;
                        t.weight = 32000;
                        t.hp_max = 900;
                        t.rotate_speed = 18f;
                        t.turret_armor_1 = 280;
                        t.turret_armor_2 = 220;
                        t.turret_armor_3 = 200;
                        dic[Tet100TurretId] = t;
                    }
                }
                else if (tableName == "gun")
                {
                    var dic = GetPrivateField<Dictionary<int, Table_Gun>>(mgr, "_gunDic");
                    Table_Gun donor;
                    if (dic != null && !dic.ContainsKey(Tet100GunId) && dic.TryGetValue(DonorGunId, out donor))
                    {
                        var g = CloneFields(donor);
                        g.id = Tet100GunId;
                        g.name = "t_gun_name_TET100";
                        g.level = 10;
                        g.price = 380000;
                        g.caliber = 130;
                        g.angle_up = -30f;
                        g.angle_down = 8f;
                        g.accuracy_min = 0.34f;
                        g.accuracy_max = 0.36f;
                        g.accuracy_real = 0.35f;
                        g.aim_min = 2.3f;
                        g.aim_max = 2.5f;
                        g.reload_min = 12f;
                        g.reload_max = 12f;
                        g.weight = 4200;
                        g.ammo_load = 56;
                        g.ammo1_id = Tet100Shell1Id;
                        g.ammo1_ratio = 0.70f;
                        g.ammo2_id = Tet100Shell2Id;
                        g.ammo2_ratio = 0.15f;
                        g.ammo3_id = Tet100Shell3Id;
                        g.ammo3_ratio = 0.15f;
                        g.use_turret = Tet100TurretId.ToString();
                        g.use_vehicle = Tet100VehicleId.ToString();
                        g.clip_count = 2;
                        g.clip_cd = 4f;
                        g.fire_count = 2;
                        SetFieldIfExists(g, "fire_cd", 1.0f);
                        dic[Tet100GunId] = g;
                    }
                    InjectTet100Shells(mgr);
                }
                else if (tableName == "shell")
                {
                    InjectTet100Shells(mgr);
                }
                else if (tableName == "vehicle")
                {
                    var dic = GetPrivateField<Dictionary<int, Table_Vehicle>>(mgr, "_vehicleDic");
                    Table_Vehicle donor;
                    if (dic != null && !dic.ContainsKey(Tet100VehicleId) && dic.TryGetValue(DonorVehicleId, out donor))
                    {
                        var v = CloneFields(donor);
                        v.id = Tet100VehicleId;
                        v.name = "t_vehicle_name_TET100";
                        v.description = "t_vehicle_desc_TET100";
                        v.icon = Tet100IconId.ToString();
                        SetFieldIfExists(v, "bigicon", Tet100IconId.ToString());
                        v.level = 10;
                        v.type = 3; // Heavy
                        v.nation = 1; // USSR
                        v.price = 35000;
                        v.currency = 2;
                        v.in_shop = 1;
                        v.speed_forward = 25f;
                        v.speed_back = 15f;
                        v.accuracy_standard = 0.36f;
                        v.reload_standard = 12f;
                        v.aim_standard = 2.5f;
                        v.hull = Tet100HullId;
                        v.chassis = Tet100ChassisId;
                        v.turret = Tet100TurretId;
                        v.gun = Tet100GunId;
                        v.use_gun = Tet100GunId.ToString();
                        v.use_turret = Tet100TurretId.ToString();
                        v.use_chassis = Tet100ChassisId.ToString();
                        v.length = 10.5f;
                        v.width = 4.14f;
                        SetFieldIfExists(v, "height", 4.43f);
                        dic[Tet100VehicleId] = v;
                        InjectModuleResearch(mgr);
                        InjectTet100Shells(mgr);
                        Debug.Log("[GwtCustomTanks] Registered TET-100 (id=211) in _vehicleDic.");
                    }
                    EnsureCrewVoiceFallbacks(mgr);
                    EnsureEngineAudioFallbacks(mgr);
                    UnlockHiddenMaps(mgr);
                }
                else if (tableName == "engine")
                {
                    EnsureEngineAudioFallbacks(mgr);
                }
                else if (tableName == "battlemap")
                {
                    UnlockHiddenMaps(mgr);
                }
                else if (tableName == "voice")
                {
                    EnsureCrewVoiceFallbacks(mgr);
                }
                else if (tableName == "techtree")
                {
                    var dic = GetPrivateField<Dictionary<int, Table_Techtree_ussr>>(mgr, "_techTreeDic");
                    Table_Techtree_ussr donor;
                    if (dic != null && dic.TryGetValue(DonorTechId, out donor))
                    {
                        bool exists = false;
                        foreach (var kv in dic)
                        {
                            if (kv.Value != null && kv.Value.vehicleID == Tet100VehicleId) { exists = true; break; }
                        }
                        if (!exists)
                        {
                            int nextId = 1;
                            while (dic.ContainsKey(nextId)) nextId++;
                            var tt = CloneFields(donor);
                            tt.id = nextId;
                            tt.vehicleID = Tet100VehicleId;
                            tt.icon = Tet100IconId.ToString();
                            SetFieldIfExists(tt, "module_start_id", Tet100ResId);
                            dic[nextId] = tt;
                        }
                    }
                }
                else if (tableName == "module_research")
                {
                    InjectModuleResearch(mgr);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[GwtCustomTanks] OnTableLoaded(" + tableName + ") error: " + ex);
            }
        }

        // Unlock 3 hidden full scenes present in AssetBundles/17/ (018 GreatCanyon,
        // 019 WinterForest, 024 Lion) whose Table_Battlemap.Mapasset was redirected to "Berlin",
        // and extend camera render_range across all maps so allied 3D tanks remain visible
        // beyond the 400m render circle (while enemies stay strictly server-gated at 400m).
        public const int MinFullMapRenderRange = 1600;

        private static void UnlockHiddenMaps(GameTableMgr mgr)
        {
            if (_hiddenMapsUnlocked || mgr == null) return;
            try
            {
                var dic = GetPrivateField<Dictionary<int, Table_Battlemap>>(mgr, "_battlemapDic");
                if (dic == null || dic.Count == 0) return;
                _hiddenMapsUnlocked = true;

                int patched = 0;
                patched += PatchBattlemapAsset(dic, 47, "GreatCanyon",  "GreatCanyon.raw",  true);
                patched += PatchBattlemapAsset(dic, 48, "GreatCanyon",  "GreatCanyon.raw",  true);
                patched += PatchBattlemapAsset(dic, 49, "GreatCanyon",  "GreatCanyon.raw",  true);
                patched += PatchBattlemapAsset(dic, 50, "GreatCanyon",  "GreatCanyon.raw",  true);
                patched += PatchBattlemapAsset(dic, 51, "WinterForest", "WinterForest.raw", false);
                patched += PatchBattlemapAsset(dic, 52, "WinterForest", "WinterForest.raw", false);
                patched += PatchBattlemapAsset(dic, 53, "WinterForest", "WinterForest.raw", false);
                patched += PatchBattlemapAsset(dic, 54, "WinterForest", "WinterForest.raw", false);
                patched += PatchBattlemapAsset(dic, 70, "Lion",         "Lion.raw",         false);

                int extended = ExtendBattlemapRenderRange(dic);

                if (patched > 0 || extended > 0)
                    Debug.Log("[GwtCustomTanks] Battlemaps patched=" + patched + ", full-map render_range extended=" + extended + " entries.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[GwtCustomTanks] UnlockHiddenMaps error: " + ex);
            }
        }

        private static int ExtendBattlemapRenderRange(Dictionary<int, Table_Battlemap> dic)
        {
            int extended = 0;
            foreach (var kv in dic)
            {
                var m = kv.Value;
                if (m == null) continue;
                double len = m.MAP_length > 0 ? m.MAP_length : 1000;
                double wid = m.MAP_width  > 0 ? m.MAP_width  : 1000;
                int mapDiag = (int)Math.Ceiling(Math.Sqrt(len * len + wid * wid));
                int desired = Math.Max(MinFullMapRenderRange, mapDiag + 200);
                if (m.render_range < desired)
                {
                    m.render_range = desired;
                    extended++;
                }
            }
            return extended;
        }

        private static int PatchBattlemapAsset(Dictionary<int, Table_Battlemap> dic, int mapId, string asset, string heightMap, bool fillLargeGps)
        {
            Table_Battlemap m;
            if (!dic.TryGetValue(mapId, out m) || m == null) return 0;
            m.Mapasset = asset;
            m.height_Map = heightMap;
            if (fillLargeGps && string.IsNullOrEmpty(m.gps_large_map) && !string.IsNullOrEmpty(m.gps_map))
                m.gps_large_map = m.gps_map;
            return 1;
        }

        private static void InjectModuleResearch(GameTableMgr mgr)
        {
            var fi = typeof(GameTableMgr).GetField("_modulesResearchArray", BindingFlags.Instance | BindingFlags.NonPublic);
            if (object.ReferenceEquals(fi, null)) return;
            var arr = fi.GetValue(mgr) as Table_Module_research[];
            if (arr == null || DonorResId >= arr.Length || arr[DonorResId] == null) return;
            if (arr.Length <= Tet100ResId)
            {
                var resized = new Table_Module_research[Tet100ResId + 1];
                Array.Copy(arr, resized, arr.Length);
                arr = resized;
                fi.SetValue(mgr, arr);
            }
            if (arr[Tet100ResId] != null) return;
            var mr = CloneFields(arr[DonorResId]);
            mr.id = Tet100ResId;
            mr.vehicle = Tet100VehicleId;
            mr.node_id = 1;
            SetFieldIfExists(mr, "type_id", Tet100VehicleId);
            SetFieldIfExists(mr, "part_id", Tet100VehicleId);
            arr[Tet100ResId] = mr;
        }

        private static void InjectTet100Shells(GameTableMgr mgr)
        {
            var dic = GetPrivateField<Dictionary<int, Table_Shell>>(mgr, "_shellDic");
            if (dic == null || dic.Count == 0) return;
            // 2-shell burst (fire_count=2), 1s burst CD (clip_cd=1f): 600 damage per shell
            InjectShellClone(dic, DonorShell1Id, Tet100Shell1Id, 600);
            InjectShellClone(dic, DonorShell2Id, Tet100Shell2Id, 600);
            InjectShellClone(dic, DonorShell3Id, Tet100Shell3Id, 600);
        }

        private static void InjectShellClone(Dictionary<int, Table_Shell> dic, int donorId, int newId, int damageHp)
        {
            Table_Shell donor;
            if (dic.ContainsKey(newId) || !dic.TryGetValue(donorId, out donor) || donor == null) return;
            var s = CloneFields(donor);
            s.id = newId;
            s.damage_hp = damageHp;
            dic[newId] = s;
        }

        // ── 4. Register real TET-100 PNG icon into ResourcesManager ───────────
        public static void EnsureCustomIcon(ResourcesManager mgr, int id)
        {
            if (id != Tet100IconId || mgr == null) return;
            try
            {
                var dic = GetPrivateField<Dictionary<int, Material>>(mgr, "_uiTextureIndexMaterials");
                if (dic == null || dic.ContainsKey(Tet100IconId)) return;

                string iconPath = GetCustomAssetPath("tet100_icon.png");
                if (!File.Exists(iconPath))
                {
                    Debug.LogWarning("[GwtCustomTanks] Icon not found: " + iconPath);
                    return;
                }
                byte[] bytes = File.ReadAllBytes(iconPath);
                var tex = new Texture2D(2, 2, TextureFormat.ARGB32, false);
                tex.LoadImage(bytes);
                tex.wrapMode = TextureWrapMode.Clamp;

                Shader sh = Shader.Find("Unlit/Transparent Colored") ?? Shader.Find("UI/Default") ?? Shader.Find("Sprites/Default");
                var mat = new Material(sh);
                mat.mainTexture = tex;
                dic[Tet100IconId] = mat;
                Debug.Log("[GwtCustomTanks] Loaded custom icon for TET-100 (" + tex.width + "x" + tex.height + ").");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[GwtCustomTanks] EnsureCustomIcon error: " + ex);
            }
        }

        // ── 5. Apply real TET-100 3D meshes, DXT1 textures & pivots ───────────
        public static void ApplyCustomModel(TankModel model)
        {
            if (model == null || model.TankData == null || model.TankData.VehicleId != Tet100VehicleId)
                return;

            try
            {
                var pack = LoadTet100Pack();
                if (pack == null) return;

                // Hull (hullOffset is baked into mesh vertices so VirtualSuspension keeps Hull at Y=0 without sinking!)
                if (model.Hull != null)
                {
                    SwapMesh(model.Hull, pack.Meshes[0]);
                    model.Hull.localPosition = Vector3.zero;
                    model.Hull.localRotation = Quaternion.identity;
                    model.Hull.localScale = Vector3.one;
                    if (model.HullColliderCollider != null)
                        model.HullColliderCollider.sharedMesh = pack.Meshes[0];
                    ApplyTextureToPart(model, model.Hull, "_hullMaterial", pack.Textures[0]);
                }

                // Turret pivot & mesh (includes hullOffset since Hull stays at localPosition = 0)
                if (model.BpTurret != null)
                {
                    model.BpTurret.localPosition = pack.HullOffset + pack.TurretPivot;
                    model.BpTurret.localRotation = Quaternion.identity;
                    model.BpTurret.localScale = Vector3.one;
                }
                if (model.Turret != null)
                {
                    SwapMesh(model.Turret, pack.Meshes[1]);
                    model.Turret.localPosition = Vector3.zero;
                    model.Turret.localRotation = Quaternion.identity;
                    model.Turret.localScale = Vector3.one;
                    if (model.TurretColliderCollider != null)
                        model.TurretColliderCollider.sharedMesh = pack.Meshes[1];
                    ApplyTextureToPart(model, model.Turret, "_turretMaterial", pack.Textures[1]);
                }

                // Gun pivot, mesh & muzzle FirePoint
                Transform bpGun = model.CurBpGun;
                if (bpGun != null)
                {
                    bpGun.localPosition = pack.GunPivot;
                    bpGun.localRotation = Quaternion.identity;
                    bpGun.localScale = Vector3.one;
                }
                if (model.Gun != null)
                {
                    SwapMesh(model.Gun, pack.Meshes[2]);
                    model.Gun.localPosition = Vector3.zero;
                    model.Gun.localRotation = Quaternion.identity;
                    model.Gun.localScale = Vector3.one;
                    if (model.GunColliderCollider != null)
                        model.GunColliderCollider.sharedMesh = GetTet100MantletColliderMesh();
                    ApplyTextureToPart(model, model.Gun, "_gunMaterial", pack.Textures[2]);

                    // Hide extra donor gun sub-meshes and move muzzle fire points to +5.835m
                    foreach (Transform child in model.Gun.GetComponentsInChildren<Transform>(true))
                    {
                        if (child == model.Gun) continue;
                        string n = child.name.ToLowerInvariant();
                        if (n.Contains("fire") || n.Contains("muzzle") || n.Contains("point"))
                        {
                            child.localPosition = pack.FirePoint;
                        }
                        else if (child != model.GunCollider)
                        {
                            var mf = child.GetComponent<MeshFilter>();
                            if (mf != null) mf.sharedMesh = null;
                        }
                    }
                }

                // Chassis L & R (road wheels + suspension) + separate animated track bands (v2)
                if (model.BpChassisL != null)
                {
                    model.BpChassisL.localPosition = Vector3.zero;
                    model.BpChassisL.localRotation = Quaternion.identity;
                    model.BpChassisL.localScale = Vector3.one;
                }
                if (model.BpChassisR != null)
                {
                    model.BpChassisR.localPosition = Vector3.zero;
                    model.BpChassisR.localRotation = Quaternion.identity;
                    model.BpChassisR.localScale = Vector3.one;
                }
                if (model.ChassisL != null)
                {
                    SwapMesh(model.ChassisL, pack.Meshes[3]);
                    model.ChassisL.localPosition = Vector3.zero;
                    model.ChassisL.localRotation = Quaternion.identity;
                    model.ChassisL.localScale = Vector3.one;
                    if (model.ChassisLColliderCollider != null)
                        model.ChassisLColliderCollider.sharedMesh = pack.Meshes[3];
                    ApplyTextureToPart(model, model.ChassisL, "_chassisMaterial", pack.Textures[3]);
                }
                if (model.ChassisR != null)
                {
                    SwapMesh(model.ChassisR, pack.Meshes[4]);
                    model.ChassisR.localPosition = Vector3.zero;
                    model.ChassisR.localRotation = Quaternion.identity;
                    model.ChassisR.localScale = Vector3.one;
                    if (model.ChassisRColliderCollider != null)
                        model.ChassisRColliderCollider.sharedMesh = pack.Meshes[4];
                    ApplyTextureToPart(model, model.ChassisR, "_chassisMaterial", pack.Textures[3]);
                }
                if (model.ChassisLCrash != null) SwapMesh(model.ChassisLCrash, pack.Meshes[3]);
                if (model.ChassisRCrash != null) SwapMesh(model.ChassisRCrash, pack.Meshes[4]);

                // Setup animated scrolling tracks when v2 pack provides separate TrackL/TrackR meshes + track texture
                if (pack.Meshes.Length >= 7 && pack.Textures.Length >= 5 && model.gameObject != null)
                {
                    var anim = model.gameObject.GetComponent<Tet100TrackAnimator>();
                    if (anim == null) anim = model.gameObject.AddComponent<Tet100TrackAnimator>();
                    anim.Setup(model, pack.Meshes[5], pack.Meshes[6], pack.Textures[4]);
                }

                // Hide donor road wheels & decal projectors (TET-100 chassis already carries its own wheels/tracks)
                HideWheels(model.LeftWheels);
                HideWheels(model.RightWheels);
                HideTransform(model.SignProjL);
                HideTransform(model.SignProjR);
                HideTransform(model.EmblemProj0);
                HideTransform(model.EmblemProj1);
                HideTransform(model.EmblemProj2);
                HideTransform(model.EmblemProj3);

                Debug.Log("[GwtCustomTanks] Applied R213_TET_100 3D model & textures!");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[GwtCustomTanks] ApplyCustomModel error: " + ex);
            }
        }

        private static void SwapMesh(Transform t, Mesh m)
        {
            if (t == null || m == null) return;
            var mf = t.GetComponent<MeshFilter>();
            if (mf != null) mf.sharedMesh = m;
        }

        private static void ApplyTextureToPart(TankModel model, Transform part, string matFieldName, Texture2D tex)
        {
            if (part == null || tex == null) return;
            var rdr = part.GetComponent<Renderer>();
            if (rdr == null) return;

            Shader sh = Shader.Find("Diffuse") ?? Shader.Find("Legacy Shaders/Diffuse") ?? Shader.Find("Mobile/Diffuse") ?? Shader.Find("Standard");
            Material mat;
            if (sh != null)
            {
                mat = new Material(sh);
                mat.mainTexture = tex;
                mat.color = Color.white;
            }
            else if (rdr.sharedMaterial != null)
            {
                mat = new Material(rdr.sharedMaterial);
                mat.mainTexture = tex;
                if (mat.HasProperty("_BumpMap")) mat.SetTexture("_BumpMap", null);
                if (mat.HasProperty("_MaskTex")) mat.SetTexture("_MaskTex", null);
                if (mat.HasProperty("_DetailTex")) mat.SetTexture("_DetailTex", null);
            }
            else
            {
                return;
            }
            rdr.sharedMaterial = mat;

            var fi = typeof(TankModel).GetField(matFieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            if (!object.ReferenceEquals(fi, null)) fi.SetValue(model, mat);
        }

        // Block clip/burst guns (TET-100, Mars 15, XM815, etc.) from firing during the pre-battle
        // countdown — stock GunContinuousFire.RequestFire forgot to check ERoomState >= Fighting.
        public static bool CanClipGunFire()
        {
            try
            {
                if (RoomGUIManager.CurWarState == WarState.Waiting || RoomGUIManager.CurWarState == WarState.Loading)
                    return false;
                if (TK.SceneRoom.Instance == null) return false;
                var room = TK.SceneRoom.Instance.GetRoom();
                if (room == null) return false;
                return room.ERoomState >= TK.ERoomState.Fighting;
            }
            catch
            {
                return true;
            }
        }

        // Prevent AimAreaUI.UpdateReloadAmmoUI from locking TankCannonballOperation.CanControl = false
        // when the currently selected shell hits 0 while other shell slots still have ammo.
        public static void KeepShellSwitchUnlocked(AimAreaUI ui)
        {
            try
            {
                if (TK.SceneRoom.Instance == null) return;
                var room = TK.SceneRoom.Instance.GetRoom();
                if (room == null) return;
                var mainPlayer = room.GetMainPlayer();
                if (mainPlayer == null || mainPlayer.ShellSlotData == null) return;

                bool hasAnyShell = false;
                var slots = mainPlayer.ShellSlotData;
                for (int i = 0; i < slots.Length; i++)
                {
                    if (slots[i] != null && slots[i].ID != 0 && slots[i].Count > 0)
                    {
                        hasAnyShell = true;
                        break;
                    }
                }
                if (!hasAnyShell) return;

                var op = UnityEngine.Object.FindObjectOfType(typeof(TankCannonballOperation)) as TankCannonballOperation;
                if (op != null)
                    op.CanControl = true;
            }
            catch { }
        }

        // Fix TET-100 track ground trails: ChassisL/R sit at localPosition=0 with vertices baked
        // at X=+/-1.536m, so stock TrackTrailGenerator computed _leftRightOffset=0 and collapsed
        // both left & right track marks into a single center trail. Separate all 4 mouths to +/-1.536m.
        public static void FixCustomTrackTrails(TrackTrailGenerator gen, PlayerProxy proxy)
        {
            if (gen == null || proxy == null || proxy.TankData == null || proxy.TankData.VehicleId != Tet100VehicleId)
                return;
            try
            {
                const float halfTrackSpacing = 1.536f; // exact center of TET100_TrackL / TET100_TrackR
                const float trackWidth = 0.88f;        // real TET-100 track tread width (~0.816m * 1.08)

                SetFieldIfExists(gen, "_leftRightOffset", halfTrackSpacing);
                SetFieldIfExists(gen, "_trackWidth", trackWidth);

                Transform genTrans = gen.transform;
                Transform[] mouthTrans = gen.TrackTrailMouthTransArr;
                if (mouthTrans != null)
                {
                    for (int i = 0; i < mouthTrans.Length; i++)
                    {
                        Transform mt = mouthTrans[i];
                        if (mt == null) continue;
                        bool isLeft = (i == 0 || i == 2); // 0=FL, 1=FR, 2=BL, 3=BR
                        Vector3 local = genTrans.InverseTransformPoint(mt.position);
                        local.x = isLeft ? -halfTrackSpacing : halfTrackSpacing;
                        mt.position = genTrans.TransformPoint(local);
                    }
                }

                TrackTrailMouth[] mouths = gen.TrackTrailMouthArr;
                if (mouths != null)
                {
                    for (int i = 0; i < mouths.Length; i++)
                    {
                        if (mouths[i] != null)
                            mouths[i].TrackWidth = trackWidth;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[GwtCustomTanks] FixCustomTrackTrails error: " + ex);
            }
        }

        private static void HideWheels(List<Transform> wheels)
        {
            if (wheels == null) return;
            for (int i = 0; i < wheels.Count; i++)
            {
                if (wheels[i] == null) continue;
                wheels[i].localScale = Vector3.zero;
                // Disable Renderer instead of nulling MeshFilter.sharedMesh so EffectAudioSync dust
                // emitter (which reads MainLeftWheels[0].mesh.bounds) never throws NullReferenceException.
                var rdr = wheels[i].GetComponent<Renderer>();
                if (rdr != null) rdr.enabled = false;
            }
        }

        private static void HideTransform(Transform t)
        {
            if (t != null) t.gameObject.SetActive(false);
        }

        private static MeshPack LoadTet100Pack()
        {
            if (_tet100Pack != null) return _tet100Pack;
            if (_packLoadAttempted) return null;
            _packLoadAttempted = true;

            string path = GetCustomAssetPath("tet100.gwtmesh");
            if (!File.Exists(path))
            {
                Debug.LogWarning("[GwtCustomTanks] Mesh pack not found: " + path);
                return null;
            }

            using (var fs = File.OpenRead(path))
            using (var br = new BinaryReader(fs))
            {
                byte[] magic = br.ReadBytes(4);
                if (magic.Length != 4 || magic[0] != 'G' || magic[1] != 'W' || magic[2] != 'T' || magic[3] != 'M')
                    throw new InvalidDataException("Invalid GWTM magic");
                int ver = br.ReadInt32();
                if (ver != 1 && ver != 2) throw new InvalidDataException("Unsupported GWTM version " + ver);

                var pack = new MeshPack();
                pack.HullOffset  = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                pack.TurretPivot = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                pack.GunPivot    = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                pack.FirePoint   = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

                int meshCount = br.ReadInt32();
                pack.Meshes = new Mesh[meshCount];
                string[] names = { "TET100_Hull", "TET100_Turret", "TET100_Gun", "TET100_ChassisL", "TET100_ChassisR", "TET100_TrackL", "TET100_TrackR" };
                for (int mi = 0; mi < meshCount; mi++)
                {
                    int vcount = br.ReadInt32();
                    var verts = new Vector3[vcount];
                    var norms = new Vector3[vcount];
                    var uvs   = new Vector2[vcount];
                    for (int i = 0; i < vcount; i++)
                    {
                        var v = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                        if (mi == 0) v += pack.HullOffset; // bake hull height into vertices so VirtualSuspension (Y=0) never sinks the hull
                        verts[i] = v;
                        norms[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                        uvs[i]   = new Vector2(br.ReadSingle(), br.ReadSingle());
                    }
                    int icount = br.ReadInt32();
                    var idxs = new int[icount];
                    for (int i = 0; i < icount; i++) idxs[i] = br.ReadInt32();

                    var mesh = new Mesh();
                    mesh.name = mi < names.Length ? names[mi] : ("TET100_" + mi);
                    mesh.vertices = verts;
                    mesh.normals = norms;
                    mesh.uv = uvs;
                    mesh.triangles = idxs;
                    mesh.RecalculateBounds();
                    pack.Meshes[mi] = mesh;
                }

                int texCount = br.ReadInt32();
                pack.Textures = new Texture2D[texCount];
                for (int ti = 0; ti < texCount; ti++)
                {
                    int w = br.ReadInt32();
                    int h = br.ReadInt32();
                    int mips = br.ReadInt32();
                    int fmtId = br.ReadInt32();
                    int dataLen = br.ReadInt32();
                    byte[] raw = br.ReadBytes(dataLen);

                    TextureFormat tf = fmtId == 5 ? TextureFormat.DXT5 : TextureFormat.DXT1;
                    var tex = new Texture2D(w, h, tf, mips > 1);
                    tex.LoadRawTextureData(raw);
                    tex.Apply(false, false);
                    tex.wrapMode = TextureWrapMode.Repeat;
                    pack.Textures[ti] = tex;
                }

                _tet100Pack = pack;
                Debug.Log("[GwtCustomTanks] Loaded tet100.gwtmesh v" + ver + ": " + meshCount + " meshes, " + texCount + " textures.");
                return _tet100Pack;
            }
        }

        // Compact mantlet-only box collider for GunColliderCollider so MeshRuler.GetTankBound
        // does not stretch the tank's solid BoxCollider 3m ahead of the hull along the 5.84m barrel.
        private static Mesh GetTet100MantletColliderMesh()
        {
            if (_tet100MantletColliderMesh != null) return _tet100MantletColliderMesh;
            _tet100MantletColliderMesh = CreateBoxMesh(
                "TET100_MantletCollider",
                new Vector3(-0.50f, -0.60f, 0.00f),
                new Vector3(0.62f, 0.58f, 1.05f));
            return _tet100MantletColliderMesh;
        }

        private static Mesh CreateBoxMesh(string name, Vector3 min, Vector3 max)
        {
            var m = new Mesh();
            m.name = name;
            m.vertices = new Vector3[]
            {
                new Vector3(min.x, min.y, min.z),
                new Vector3(max.x, min.y, min.z),
                new Vector3(max.x, max.y, min.z),
                new Vector3(min.x, max.y, min.z),
                new Vector3(min.x, min.y, max.z),
                new Vector3(max.x, min.y, max.z),
                new Vector3(max.x, max.y, max.z),
                new Vector3(min.x, max.y, max.z),
            };
            m.triangles = new int[]
            {
                0, 2, 1, 0, 3, 2, // back (-Z)
                4, 5, 6, 4, 6, 7, // front (+Z)
                0, 7, 3, 0, 4, 7, // left (-X)
                1, 2, 6, 1, 6, 5, // right (+X)
                3, 7, 6, 3, 6, 2, // top (+Y)
                0, 1, 5, 0, 5, 4, // bottom (-Y)
            };
            m.RecalculateNormals();
            m.RecalculateBounds();
            return m;
        }

        // Engine 189 (2DG8-M on TET-100 / Obj279) and several Soviet Tier X engines (185, 203)
        // reference wait_audio=76, whose bundle AssetBundles/3/76 is missing from the client.
        // Because EffectAudioSync.PlayAudio() requires Idle, Drive, and Climb AudioSources to ALL
        // be non-null, a missing wait_audio mutes the entire engine. Remap broken IDs to the
        // authentic Soviet Tier X heavy diesel trio (79/80/90, IS-7 / 1K-17, all present in AssetBundles/3/).
        private static void EnsureEngineAudioFallbacks(GameTableMgr mgr)
        {
            if (_engineAudioFallbackApplied || mgr == null) return;
            var dic = GetPrivateField<Dictionary<int, Table_Engine>>(mgr, "_engineDic");
            if (dic == null || dic.Count == 0) return;
            _engineAudioFallbackApplied = true;
            int patched = 0;
            foreach (var kv in dic)
            {
                var e = kv.Value;
                if (e == null) continue;
                if (e.wait_audio == 76 || e.wait_audio <= 0 || e.drive_audio <= 0 || e.climb_audio <= 0)
                {
                    e.wait_audio = 79;
                    e.drive_audio = 80;
                    e.climb_audio = 90;
                    patched++;
                }
            }
            if (patched > 0)
                Debug.Log("[GwtCustomTanks] Patched " + patched + " Table_Engine entries with valid Soviet heavy diesel audio (79/80/90).");
        }

        // CrewVoiceManager.TryGetVoiceId hardcodes isMan=false (reads hp_*_woman columns).
        // Populate any empty/zero woman columns from the corresponding man columns so every
        // battle voice event plays reliably across all HP tiers.
        private static void EnsureCrewVoiceFallbacks(GameTableMgr mgr)
        {
            if (_voiceFallbackApplied || mgr == null) return;
            var dic = GetPrivateField<Dictionary<int, Table_Voice>>(mgr, "_crewVoiceDic");
            if (dic == null || dic.Count == 0) return;
            _voiceFallbackApplied = true;
            int patched = 0;
            foreach (var kv in dic)
            {
                var v = kv.Value;
                if (v == null) continue;
                string fallbackMan = FirstValidVoice(v.hp_100_man, v.hp_70_man, v.hp_30_man);
                if (IsEmptyVoice(v.hp_100_woman))
                {
                    string src = FirstValidVoice(v.hp_100_man, fallbackMan, null);
                    if (src != null) { v.hp_100_woman = src; patched++; }
                }
                if (IsEmptyVoice(v.hp_70_woman))
                {
                    string src = FirstValidVoice(v.hp_70_man, v.hp_100_woman, fallbackMan);
                    if (src != null) { v.hp_70_woman = src; patched++; }
                }
                if (IsEmptyVoice(v.hp_30_woman))
                {
                    string src = FirstValidVoice(v.hp_30_man, v.hp_70_woman, v.hp_100_woman);
                    if (src != null) { v.hp_30_woman = src; patched++; }
                }
            }
            if (patched > 0)
                Debug.Log("[GwtCustomTanks] Populated " + patched + " missing crew voice fallback entries.");
        }

        private static bool IsEmptyVoice(string s)
        {
            if (string.IsNullOrEmpty(s)) return true;
            string t = s.Trim();
            return t.Length == 0 || t == "0";
        }

        private static string FirstValidVoice(string a, string b, string c)
        {
            if (!IsEmptyVoice(a)) return a;
            if (!IsEmptyVoice(b)) return b;
            if (!IsEmptyVoice(c)) return c;
            return null;
        }

        private static string GetCustomAssetPath(string fileName)
        {
            string gameRoot = Directory.GetParent(Application.dataPath).FullName;
            return Path.Combine(Path.Combine(Path.Combine(gameRoot, "AssetBundles"), "custom"), fileName);
        }

        private static T GetPrivateField<T>(object obj, string fieldName) where T : class
        {
            var fi = obj.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            return !object.ReferenceEquals(fi, null) ? fi.GetValue(obj) as T : null;
        }

        private static T CloneFields<T>(T src) where T : new()
        {
            var dst = new T();
            var fields = typeof(T).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].IsInitOnly) continue;
                fields[i].SetValue(dst, fields[i].GetValue(src));
            }
            return dst;
        }

        private static void SetFieldIfExists(object obj, string fieldName, object value)
        {
            var fi = obj.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (!object.ReferenceEquals(fi, null) && !fi.IsInitOnly)
            {
                if (object.ReferenceEquals(fi.FieldType, typeof(int)) && value is float) value = (int)(float)value;
                else if (object.ReferenceEquals(fi.FieldType, typeof(float)) && value is int) value = (float)(int)value;
                fi.SetValue(obj, value);
            }
        }
    }

    public sealed class Tet100TrackAnimator : MonoBehaviour
    {
        private Material _matL;
        private Material _matR;
        private Renderer _trackLRdr;
        private Renderer _trackRRdr;
        private Renderer _chassisLRdr;
        private Renderer _chassisRRdr;
        private Vector3 _lastPos;
        private float _lastYaw;
        private float _offL;
        private float _offR;
        private bool _initialized;

        public void Setup(TankModel model, Mesh trackL, Mesh trackR, Texture2D trackTex)
        {
            if (model == null || trackL == null || trackR == null || trackTex == null) return;
            _chassisLRdr = model.ChassisL != null ? model.ChassisL.GetComponent<Renderer>() : null;
            _chassisRRdr = model.ChassisR != null ? model.ChassisR.GetComponent<Renderer>() : null;

            Transform parentL = model.BpChassisL != null ? model.BpChassisL : model.transform;
            Transform parentR = model.BpChassisR != null ? model.BpChassisR : model.transform;

            _trackLRdr = EnsureTrackChild(parentL, "TET100_TrackL", trackL, trackTex, out _matL);
            _trackRRdr = EnsureTrackChild(parentR, "TET100_TrackR", trackR, trackTex, out _matR);

            _lastPos = transform.position;
            _lastYaw = transform.eulerAngles.y;
            _initialized = true;
        }

        private static Renderer EnsureTrackChild(Transform parent, string childName, Mesh mesh, Texture2D tex, out Material mat)
        {
            Transform existing = parent.Find(childName);
            GameObject go;
            if (existing != null)
            {
                go = existing.gameObject;
            }
            else
            {
                go = new GameObject(childName);
                go.layer = parent.gameObject.layer;
                go.transform.parent = parent;
            }
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            var mf = go.GetComponent<MeshFilter>();
            if (mf == null) mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;

            var mr = go.GetComponent<MeshRenderer>();
            if (mr == null) mr = go.AddComponent<MeshRenderer>();

            Shader sh = Shader.Find("Transparent/Cutout/Diffuse")
                     ?? Shader.Find("Diffuse")
                     ?? Shader.Find("Legacy Shaders/Diffuse")
                     ?? Shader.Find("Mobile/Diffuse")
                     ?? Shader.Find("Standard");
            mat = new Material(sh);
            mat.mainTexture = tex;
            mat.color = Color.white;
            if (mat.HasProperty("_Cutoff")) mat.SetFloat("_Cutoff", 0.35f);
            mr.sharedMaterial = mat;
            return mr;
        }

        private void LateUpdate()
        {
            if (!_initialized) return;

            if (_trackLRdr != null && _chassisLRdr != null) _trackLRdr.enabled = _chassisLRdr.enabled;
            if (_trackRRdr != null && _chassisRRdr != null) _trackRRdr.enabled = _chassisRRdr.enabled;

            Vector3 curPos = transform.position;
            float curYaw = transform.eulerAngles.y;
            Vector3 dp = curPos - _lastPos;
            float dYaw = Mathf.DeltaAngle(_lastYaw, curYaw);
            _lastPos = curPos;
            _lastYaw = curYaw;

            // Ignore spawn/respawn teleports
            if (dp.sqrMagnitude > 25f) return;

            float ds = Vector3.Dot(dp, transform.forward);
            // Half-trackwidth ~1.65m: turning right (+dYaw) moves left track forward and right track backward
            float turnArc = dYaw * Mathf.Deg2Rad * 1.65f;
            float dsL = ds + turnArc;
            float dsR = ds - turnArc;

            if (Mathf.Abs(dsL) > 0.0001f && _matL != null)
            {
                _offL = (_offL - dsL * 1.15f) % 1f;
                _matL.mainTextureOffset = new Vector2(0f, _offL);
            }
            if (Mathf.Abs(dsR) > 0.0001f && _matR != null)
            {
                _offR = (_offR - dsR * 1.15f) % 1f;
                _matR.mainTextureOffset = new Vector2(0f, _offR);
            }
        }
    }
}
