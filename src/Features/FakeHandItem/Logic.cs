// 作用：维护伪造手持外观的三态状态机、选项枚举与发包；不负责配置声明与补丁挂载。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Data;
using DT_Tools.Core;
using DT_Tools.Game;
using Protocol;
using UnityEngine;

namespace DT_Tools.Features.FakeHandItem
{
    internal static class FakeHandItemLogic
    {
        private const float TickInterval = 0.2f;
        private const float ResendInterval = 1f;
        private const float EmptyLogInterval = 30f;

        private enum VisualState
        {
            Unknown,
            Real,
            Fake,
            Empty,
        }

        private static readonly Dictionary<int, string> RiskyReasons = new Dictionary<int, string>
        {
            [Define.ITEM_ID_BATTERY_FULL] = "服务端 Bio/Warp 在 Hand 为空时直接读取 player.Hand，会让房主空引用",
            [Define.ITEM_ID_REDMINERAL] = "Collector/Craft 直接按 HandItemId 结算，可无实物推进任务",
            [Define.ITEM_ID_GREENMINERAL] = "Collector/Craft 直接按 HandItemId 结算，可无实物推进任务",
            [Define.ITEM_ID_BLUEMINERAL] = "Collector/Craft 直接按 HandItemId 结算，可无实物推进任务",
        };

        private static VisualState _state = VisualState.Unknown;
        private static bool _hasLast;
        private static int _lastValue;
        private static int _lastDataId;
        private static bool _lastWasFake;
        private static float _lastSendTime;
        private static float _nextTickTime;
        private static float _nextEmptyLogTime;
        private static int _checkedTarget = int.MinValue;
        private static int _riskyHintTarget = int.MinValue;

        public static void BindOptions()
            => OptionProviders.Bind(
                Engine.SectionOf<FakeHandItemFeature>(),
                nameof(FakeHandItemFeature.TargetDataId),
                BuildOptions);

        public static void Reset()
        {
            _state = VisualState.Unknown;
            _hasLast = false;
            _lastValue = 0;
            _lastDataId = 0;
            _lastWasFake = false;
            _lastSendTime = 0f;
            _nextTickTime = 0f;
            _nextEmptyLogTime = 0f;
            _checkedTarget = int.MinValue;
            _riskyHintTarget = int.MinValue;
        }

        public static void DisableAndClear()
        {
            try
            {
                TryGetContext(out MyPlayer my);
                ClearApplied(my);
            }
            catch (Exception ex)
            {
                Log.Warn<FakeHandItemFeature>(ex, "关闭时清理伪造手持值失败");
            }

            Reset();
        }

        public static void Tick()
        {
            if (!Engine.Enabled<FakeHandItemFeature>())
                return;

            float now = Time.time;
            if (now < _nextTickTime)
                return;
            _nextTickTime = now + TickInterval;

            try
            {
                Evaluate(now);
            }
            catch (Exception ex)
            {
                Log.Warn<FakeHandItemFeature>(ex, "状态刷新失败");
            }
        }

        public static void OnPhaseChanged(EGameState state)
        {
            _state = VisualState.Unknown;
            _hasLast = false;
            _nextTickTime = 0f;
        }

        public static void OnWeaponInserted(ItemInfo info)
        {
            if (!Engine.Enabled<FakeHandItemFeature>())
                return;

            if (info == null || info.ObjectId <= 0)
            {
                _state = VisualState.Unknown;
                _hasLast = false;
                return;
            }

            try
            {
                if (!TryGetContext(out MyPlayer my) || !CanRun(my))
                    return;
                if (my.Inventory.Hand.DataId != 0)
                    return;

                if (my.PublicInfo.HandItemId == info.DataId)
                {
                    _state = VisualState.Real;
                    Remember(info.ObjectId, info.DataId, isFake: false);
                    return;
                }

                if (!Send(info.ObjectId, out string error))
                {
                    Log.Warn<FakeHandItemFeature>($"武器手持同步发包失败：{error}");
                    return;
                }

                _state = VisualState.Real;
                Remember(info.ObjectId, info.DataId, isFake: false);
                Log.Info<FakeHandItemFeature>($"InsertWeapon 不补发 ChangeHandItem，已主动同步真实手持：DataId={info.DataId}，对象 #{info.ObjectId}。");
            }
            catch (Exception ex)
            {
                Log.Warn<FakeHandItemFeature>(ex, "处理武器入手失败");
            }
        }

        public static IReadOnlyList<ConfigOption> BuildOptions()
        {
            var options = new List<ConfigOption>();
            var seen = new HashSet<int>();
            try
            {
                Dictionary<int, ItemData> dic = Managers.Data?.ItemDic;
                if (dic != null)
                {
                    foreach (KeyValuePair<int, ItemData> kv in dic.OrderBy(p => p.Key))
                    {
                        ItemData data = kv.Value;
                        if (data == null || !IsHandHeld(data.Type))
                            continue;

                        string label = FormatLabel(kv.Key, data);
                        if (RiskyReasons.TryGetValue(kv.Key, out string reason))
                            label += $"（风险：{reason}）";

                        options.Add(new ConfigOption(kv.Key.ToString(CultureInfo.InvariantCulture), label));
                        seen.Add(kv.Key);
                    }
                }
            }
            catch
            {
            }

            int current = FakeHandItemFeature.TargetDataId;
            if (!seen.Contains(current))
            {
                options.Add(new ConfigOption(
                    current.ToString(CultureInfo.InvariantCulture),
                    $"{current}（物品表未加载或非可手持，暂无法确认）"));
            }

            return options;
        }

        private static void Evaluate(float now)
        {
            if (!TryGetContext(out MyPlayer my) || !CanRun(my))
            {
                _state = VisualState.Unknown;
                _hasLast = false;
                return;
            }

            int target = FakeHandItemFeature.TargetDataId;
            if (!TryGetItemData(target, out ItemData targetData))
            {
                Block(my, target, $"目标 DataId={target} 不在物品表中（或游戏数据尚未加载），无法伪造。");
                return;
            }

            if (!IsHandHeld(targetData.Type))
            {
                Block(my, target, $"目标 DataId={target} 的类型为 {targetData.Type}，不属于可手持物品，无法伪造。");
                return;
            }

            if (RiskyReasons.TryGetValue(target, out string risky) && _riskyHintTarget != target)
            {
                _riskyHintTarget = target;
                Log.Warn<FakeHandItemFeature>($"目标 DataId={target} 存在已知风险：{risky}。功能仍会生效，请自行确认。");
            }

            _checkedTarget = int.MinValue;

            int handData = my.Inventory.Hand.DataId;
            if (handData != 0)
            {
                Apply(my, VisualState.Real, my.Inventory.Hand.Info.ObjectId, handData, "真实手持（Hand）", now);
                return;
            }

            int weaponData = my.Inventory.Weapon.DataId;
            if (weaponData != 0 && my.PublicInfo.HandItemId == weaponData)
            {
                Apply(my, VisualState.Real, my.Inventory.Weapon.Info.ObjectId, weaponData, "真实手持（武器槽）", now);
                return;
            }

            if (!TryFindSource(target, out int fakeObjectId, out int holderCount))
            {
                if (_state != VisualState.Empty || now >= _nextEmptyLogTime)
                {
                    _nextEmptyLogTime = now + EmptyLogInterval;
                    Log.Warn<FakeHandItemFeature>($"未找到 DataId={target} 的现存物品对象（当前可见 ItemHolder {holderCount} 个），无法伪造外观，手上保持原样。");
                }
                _state = VisualState.Empty;
                return;
            }

            Apply(my, VisualState.Fake, fakeObjectId, target, $"伪造外观 {FormatLabel(target, targetData)}", now);
        }

        private static void Block(MyPlayer my, int target, string message)
        {
            if (_checkedTarget != target)
            {
                _checkedTarget = target;
                Log.Warn<FakeHandItemFeature>(message);
            }

            _state = VisualState.Empty;
            ClearApplied(my);
        }

        private static void Apply(MyPlayer my, VisualState state, int objectId, int dataId, string reason, float now)
        {
            bool stateChanged = _state != state;
            _state = state;

            if (my.PublicInfo.HandItemId == dataId)
            {
                Remember(objectId, dataId, state == VisualState.Fake);
                if (stateChanged)
                    Log.Info<FakeHandItemFeature>($"{reason}：DataId={dataId}，服务端显示已一致，不发包。");
                return;
            }

            if (_hasLast && _lastValue == objectId && _lastDataId == dataId && now - _lastSendTime < ResendInterval)
                return;

            bool valueChanged = !_hasLast || _lastValue != objectId || _lastDataId != dataId;
            if (!Send(objectId, out string error))
            {
                Log.Warn<FakeHandItemFeature>($"发送 ChangeHandItem 失败（DataId={dataId}，对象 #{objectId}）：{error}");
                return;
            }

            Remember(objectId, dataId, state == VisualState.Fake);
            _lastSendTime = now;
            if (stateChanged || valueChanged)
                Log.Info<FakeHandItemFeature>($"{reason}：DataId={dataId}，对象 #{objectId}，已发包。");
        }

        private static void ClearApplied(MyPlayer my)
        {
            if (!_hasLast || !_lastWasFake || my == null || my.PublicInfo == null)
                return;
            if (my.Inventory != null && my.Inventory.Hand.DataId != 0)
                return;
            if (my.PublicInfo.HandItemId != _lastDataId)
                return;

            if (!Send(-1, out string error))
                Log.Warn<FakeHandItemFeature>($"清理伪造手持值失败：{error}");
            else
                _hasLast = false;
        }

        private static void Remember(int value, int dataId, bool isFake)
        {
            _hasLast = true;
            _lastValue = value;
            _lastDataId = dataId;
            _lastWasFake = isFake;
        }

        private static bool TryFindSource(int dataId, out int objectId, out int holderCount)
        {
            objectId = 0;
            holderCount = 0;

            Dictionary<int, DeviceBase> cache = Managers.Device?.Cache;
            if (cache == null)
                return false;

            foreach (KeyValuePair<int, DeviceBase> kv in cache)
            {
                DeviceBase device = kv.Value;
                if (device == null || device.DeviceType != EDeviceType.ItemHolder)
                    continue;

                holderCount++;
                DeviceInfo info = device.Info;
                if (info == null || info.StateList == null || info.StateList.Count == 0)
                    continue;
                if (info.StateList[0] != dataId)
                    continue;

                int id = info.DeviceId;
                if (id <= 0)
                    continue;
                if (objectId == 0 || id < objectId)
                    objectId = id;
            }

            return objectId != 0;
        }

        private static bool CanRun(MyPlayer my)
        {
            if (my == null || my.PublicInfo == null || my.Inventory == null)
                return false;
            if (Managers.Game == null || Managers.Game.State != EGameState.Survive)
                return false;
            if (!Managers.Game.IsAlive)
                return false;
            if (my.Color != EPlayerColor.White)
                return false;
            if (my.IsSpectator)
                return false;
            if (TabletOpen())
                return false;

            switch (my.State)
            {
                case EPlayerState.Idle:
                case EPlayerState.Run:
                case EPlayerState.Interact:
                case EPlayerState.Attack:
                case EPlayerState.Knockback:
                    return true;
                default:
                    return false;
            }
        }

        private static bool TabletOpen()
        {
            try
            {
                return Managers.Tablet != null
                       && Managers.Tablet.Tablet != null
                       && Managers.Tablet.Tablet.isActiveAndEnabled;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryGetContext(out MyPlayer my)
        {
            my = Managers.Player?.MyPlayer;
            return my != null && my.PublicInfo != null && my.Inventory != null;
        }

        private static bool TryGetItemData(int dataId, out ItemData data)
        {
            data = null;
            Dictionary<int, ItemData> dic = Managers.Data?.ItemDic;
            return dic != null && dic.TryGetValue(dataId, out data) && data != null;
        }

        private static bool IsHandHeld(EItemType type)
            => type == EItemType.Active || type == EItemType.Passive || type == EItemType.Weapon;

        private static string FormatLabel(int dataId, ItemData data)
        {
            string name = LocalizedName(data);
            return string.IsNullOrEmpty(name)
                ? dataId.ToString(CultureInfo.InvariantCulture)
                : $"{dataId} {name}";
        }

        private static string LocalizedName(ItemData data)
        {
            if (data == null || string.IsNullOrEmpty(data.NameTextID))
                return null;

            Dictionary<string, TextData> dic = Managers.Data?.TextDic;
            if (dic == null || !dic.TryGetValue(data.NameTextID, out TextData text) || text == null)
                return null;
            return string.IsNullOrEmpty(text.Text) ? null : text.Text;
        }

        private static bool Send(int objectId, out string error)
            => ClientPackets.TrySend(new C_MODIFY_PLAYER
            {
                Type = EModifyPlayerEvent.ChangeHandItem,
                Value = objectId,
            }, out error);
    }
}
