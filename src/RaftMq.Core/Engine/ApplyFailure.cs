using System.Text;

namespace RaftMq.Engine;

/// <summary>
/// The text form of an exception a state machine threw applying a command: the UTF-8 text of its
/// full type name, a line feed and its message. Forwarded answers and cached session outcomes carry
/// it, and the node that receives it throws <see cref="RemoteApplyException"/>.
/// </summary>
internal static class ApplyFailure
{
    /// <summary>
    /// Describes <paramref name="failure"/>; a <see cref="RemoteApplyException"/> keeps the type it names.
    /// </summary>
    public static ReadOnlyMemory<byte> Describe(Exception failure) =>
        failure is RemoteApplyException { ExceptionType: { } type } remote
            ? Encoding.UTF8.GetBytes($"{type}\n{remote.Message}")
            : Encoding.UTF8.GetBytes($"{failure.GetType().FullName}\n{failure.Message}");

    /// <summary>
    /// Returns the exception to throw for a description <see cref="Describe"/> wrote.
    /// </summary>
    public static RemoteApplyException ToException(ReadOnlyMemory<byte> description)
    {
        var text = Encoding.UTF8.GetString(description.Span);
        var split = text.IndexOf('\n', StringComparison.Ordinal);
        return split < 0
            ? new RemoteApplyException(text)
            : new RemoteApplyException(text[..split], text[(split + 1)..]);
    }
}
