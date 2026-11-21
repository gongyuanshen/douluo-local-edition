using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class InventoryService
{
    public void WarmPublicationSources(SaveData data)
    {
        if(data.FormationReceiptAudit?.TitleAcquisition is null && data.FormationReceiptAudit?.Mine is null) return;
        _titlePublication.Value.WarmPublicationSources(data);
    }
    // Source- or Mine-enabled stores publish these consumers under the same store lock as
    // their existing transaction. The original inventory receipt remains frozen.
    private T PublishSourceItem<T>(SaveData data, ulong accountId, T response, uint command, DateTimeOffset now) where T : IMessage<T>
    {
        if (command is not (54 or 55 or 56) || (data.FormationReceiptAudit?.TitleAcquisition is null && data.FormationReceiptAudit?.Mine is null)) return response;
        var stamp = WorldPublicationPolicy.ForAccount(data, accountId);
        var payload = _titlePublication.Value.PublishItemUse(data, accountId, response, command, stamp, now);
        return (T)response.Descriptor.Parser.ParseFrom(payload);
    }
}
