#nullable enable
using System;

namespace LocalEdition.PlayerActions
{
    internal static class VipTitleShareRules
    {
        internal static uint VipShareBasisPoints(uint vipLevel)
        {
            if (vipLevel < 16u) return 0u;
            if (vipLevel == 16u) return 1000u;
            if (vipLevel == 17u) return 3000u;
            if (vipLevel == 18u) return 5000u;
            if (vipLevel == 19u) return 7000u;
            return 10000u;
        }

        internal static bool IsValidVipShareBasisPoints(uint? basisPoints)
        {
            if (!basisPoints.HasValue) return true;
            uint v = basisPoints.Value;
            return v == 1000u || v == 3000u || v == 5000u || v == 7000u || v == 10000u;
        }

        internal static uint EffectivePartnerBasisPoints(uint badgeRatioBasisPoints, uint? vipShareBasisPoints)
        {
            uint vip = vipShareBasisPoints.HasValue ? vipShareBasisPoints.Value : 0u;
            return badgeRatioBasisPoints >= vip ? badgeRatioBasisPoints : vip;
        }

        internal static int SharePercent(uint vipLevel) => (int)(VipShareBasisPoints(vipLevel) / 100u);

        internal static string BenefitLine(uint vipLevel)
        {
            int pct = SharePercent(vipLevel);
            if (pct <= 0) return string.Empty;
            return "\n12、所有上阵魂师自动获得当前称号" + pct + "%的属性加成，无需获取或佩戴徽章；主角保持100%，不重复叠加。";
        }

        internal static string AppendBenefit(string? baseText, uint vipLevel)
        {
            string text = baseText ?? string.Empty;
            string line = BenefitLine(vipLevel);
            if (line.Length == 0 || text.IndexOf(line, StringComparison.Ordinal) >= 0)
                return text;
            return text + line;
        }

        internal static uint LocalBadgeRatioBasisPoints(uint badgeDefinitionId)
        {
            if (badgeDefinitionId == 1u) return 1000u;
            if (badgeDefinitionId == 2u) return 2000u;
            if (badgeDefinitionId == 3u) return 5000u;
            if (badgeDefinitionId == 4u) return 7500u;
            if (badgeDefinitionId == 5u) return 10000u;
            return 0u;
        }

        internal static bool IsBadgeCoveredByVip(uint badgeDefinitionId, uint vipLevel)
        {
            uint badgeRatio = LocalBadgeRatioBasisPoints(badgeDefinitionId);
            return badgeRatio > 0u && VipShareBasisPoints(vipLevel) >= badgeRatio;
        }
    }
}
