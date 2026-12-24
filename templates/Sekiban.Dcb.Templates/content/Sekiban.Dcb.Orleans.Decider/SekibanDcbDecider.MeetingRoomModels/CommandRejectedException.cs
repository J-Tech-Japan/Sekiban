namespace Dcb.MeetingRoomModels;

/// <summary>
/// Represents a business rejection of a command, which the API answers with HTTP 400.
/// </summary>
public sealed class CommandRejectedException : ApplicationException
{
    public CommandRejectedException() : base() { }

    public CommandRejectedException(string message) : base(message) { }

    public CommandRejectedException(string message, Exception innerException) : base(message, innerException) { }
}
