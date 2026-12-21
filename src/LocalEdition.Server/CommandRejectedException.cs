using DLHH.Protocol.Boot.V1;

namespace LocalEdition.Server;

public sealed class CommandRejectedException(ResultCode resultCode, string message, byte[]? payload = null) : Exception(message)
{
    public ResultCode ResultCode { get; } = resultCode;
    public byte[]? Payload { get; } = payload;
}
