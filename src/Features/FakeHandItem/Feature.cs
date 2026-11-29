// 作用：声明伪造手持外观功能的配置与生命周期；不实现状态机与补丁。
using DT_Tools.Core.Attributes;

namespace DT_Tools.Features.FakeHandItem
{
    [PatchFeature(
        "伪造手持外观：手上没有真实物品时，用场上同 DataId 的物品对象发包，使本机与其他玩家都看到你拿着该物品；真实持有物品时自动让位。",
        defaultEnabled: false,
        side: FeatureSide.Client,
        Tags = FeatureTag.PlayerVisual | FeatureTag.GameWeapon,
        Author = "梦初雪")]
    public sealed class FakeHandItemFeature
    {
        [Config("伪造外观的物品 DataId（默认 2001 小刀）。选项来自游戏物品表；带风险标记的项仅提示风险，不阻止使用。")]
        public static int TargetDataId = Define.ITEM_ID_KNIFE;

        private static void OnLoaded() => FakeHandItemLogic.BindOptions();

        private static void OnEnabled() => FakeHandItemLogic.Reset();

        private static void OnDisabled() => FakeHandItemLogic.DisableAndClear();
    }
}
