using DLHH.Protocol.Boot.V1;

namespace LocalEdition.Server;

public sealed class CommandRejectedException(ResultCode resultCode, string message) : Exception(message)
{
    public ResultCode ResultCode { get; } = resultCode;
}
