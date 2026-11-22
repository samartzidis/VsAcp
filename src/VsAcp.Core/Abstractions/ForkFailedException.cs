namespace VsAcp.Core.Abstractions;

/// <summary>
/// The agent session could not be forked (<see cref="IChatService.ForkSessionAsync"/>). The message says why, for the
/// user: a revert or a fork from here that needs the fork is not done.
/// </summary>
public sealed class ForkFailedException : Exception
{
    public ForkFailedException(string message) : base(message) { }
}
