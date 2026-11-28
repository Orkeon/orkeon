namespace Orkeon.Cli.Commands.Scripting.Loading;

/// <summary>What an async command does with a line typed while its admission quota is full (<c>whenBusy</c>, #502).</summary>
public enum CommandBusyPolicy
{
    /// <summary>The line is refused at once and its <c>dispatch</c> never runs. The default.</summary>
    Reject,

    /// <summary>The line is kept and launched, in order, when a running instance ends.</summary>
    Queue,
}
