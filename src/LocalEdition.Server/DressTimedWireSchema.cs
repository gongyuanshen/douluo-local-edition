namespace LocalEdition.Server;

// Shared finite wire numbers only; native links this file without server dependencies.
public static class DressTimedWireSchema
{
    public const string Version = "TD-local-v1";
    public const string SelectedCommodityVersion = "dress-selected-commodity-v2";
    public const string SourceSha256 = "6E9E4B57328134184551BCA8141799958FF94E833A01A7FABB808B602CAAD063";
    public const uint Command = 148;
    public const uint PushCommand = 279;
    public const uint ActivateOperation = 6;
    public const uint ReadStateOperation = 7;
    public const int SelectedCommodityField = 5;
    public const int StateSyncField = 4;
    public const int SyncVersionField = 1;
    public const int SyncSourceField = 2;
    public const int SyncAccountField = 3;
    public const int SyncCaptureAtMsField = 4;
    public const int SyncPublicationActivationField = 5;
    public const int SyncPublicationSequenceField = 6;
    public const int SyncDressDomainField = 7;
    public const int SyncTimedSequenceField = 8;
}
