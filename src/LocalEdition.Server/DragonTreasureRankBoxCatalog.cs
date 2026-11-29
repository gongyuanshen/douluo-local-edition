using System.Security.Cryptography;
using System.Text;

namespace LocalEdition.Server;

// Enables OpenChoiceItemBox (55) for the 3 BallrankingAward.lua choice boxes (40194, 40373, 40374)
// whose ChoiceOptions are already frozen in client ItemCatalog.bytes (UI 2029), without touching legacy vendor files.
public static class DragonTreasureRankBoxCatalog
{
    public const string PackageName = "dragon-treasure-rank-boxes";
    public const string Version = "dragon-treasure-rank-boxes-v1";

    private const string SourceJson = """
        {
          "schemaVersion": 1,
          "ruleVersion": "dragon-treasure-rank-boxes-v1",
          "boxes": [
            {
              "itemId": 40194,
              "mode": "ChoiceOne",
              "rewards": [
                { "optionId": 1, "rewardType": 4, "definitionId": 40185, "quantity": 1 },
                { "optionId": 2, "rewardType": 4, "definitionId": 40187, "quantity": 1 },
                { "optionId": 3, "rewardType": 4, "definitionId": 40184, "quantity": 1 },
                { "optionId": 4, "rewardType": 4, "definitionId": 40186, "quantity": 1 }
              ]
            },
            {
              "itemId": 40373,
              "mode": "ChoiceOne",
              "rewards": [
                { "optionId": 1, "rewardType": 4, "definitionId": 40063, "quantity": 2000 },
                { "optionId": 2, "rewardType": 4, "definitionId": 40370, "quantity": 2000 },
                { "optionId": 3, "rewardType": 4, "definitionId": 40368, "quantity": 50 }
              ]
            },
            {
              "itemId": 40374,
              "mode": "ChoiceOne",
              "rewards": [
                { "optionId": 1, "rewardType": 4, "definitionId": 40063, "quantity": 7500 },
                { "optionId": 2, "rewardType": 4, "definitionId": 40370, "quantity": 7500 },
                { "optionId": 3, "rewardType": 4, "definitionId": 40369, "quantity": 200 }
              ]
            }
          ],
          "randomBoxes": []
        }
        """;

    private static readonly byte[] FrozenBytes = Encoding.UTF8.GetBytes(SourceJson.Replace("\r\n", "\n", StringComparison.Ordinal));
    public static readonly string SourceSha256 = Convert.ToHexString(SHA256.HashData(FrozenBytes));

    internal static byte[] ReadSource()
    {
        if (Convert.ToHexString(SHA256.HashData(FrozenBytes)) != SourceSha256)
            throw new InvalidDataException("DragonTreasure rank choice-box source SHA256 drifted.");
        return FrozenBytes.ToArray();
    }
}
