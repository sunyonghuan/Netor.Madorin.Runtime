using System.Diagnostics.CodeAnalysis;

namespace Madorin.AI.Runtime.Cli.CommandLine;

internal enum OptionValueKind
{
    Bool,
    String,
    Int,
    Float,
    StringArray
}

[SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Mirrors the System.CommandLine Option surface.")]
public abstract class Option
{
    protected Option(string name) => Name = name;

    public string Name { get; }
    public string? Description { get; set; }
    public bool Recursive { get; set; }
    internal OptionValueKind Kind { get; init; }
}

[SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Mirrors the System.CommandLine Option surface.")]
public sealed class Option<T> : Option
{
    public Option(string name) : base(name)
    {
        Kind = ResolveKind(typeof(T));
    }

    private static OptionValueKind ResolveKind(Type type)
    {
        if (type == typeof(bool))
        {
            return OptionValueKind.Bool;
        }

        if (type == typeof(string))
        {
            return OptionValueKind.String;
        }

        if (type == typeof(string[]))
        {
            return OptionValueKind.StringArray;
        }

        if (type == typeof(int) || type == typeof(int?))
        {
            return OptionValueKind.Int;
        }

        if (type == typeof(float) || type == typeof(float?))
        {
            return OptionValueKind.Float;
        }

        return OptionValueKind.String;
    }
}

public abstract class Argument
{
    protected Argument(string name) => Name = name;

    public string Name { get; }
    public string? Description { get; set; }
    public ArgumentArity Arity { get; set; } = ArgumentArity.ExactlyOne;
}

public sealed class Argument<T> : Argument
{
    public Argument(string name) : base(name)
    {
    }
}

public sealed record ArgumentArity(int MinimumNumberOfValues, int MaximumNumberOfValues)
{
    public static ArgumentArity ZeroOrOne { get; } = new(0, 1);
    public static ArgumentArity ExactlyOne { get; } = new(1, 1);
}

public class Command
{
    private Func<ParseResult, Task<int>>? _action;

    public Command(string name, string description)
    {
        Name = name;
        Description = description;
    }

    public string Name { get; }
    public string Description { get; }
    public List<Command> Subcommands { get; } = [];
    public List<Option> Options { get; } = [];
    public List<Argument> Arguments { get; } = [];

    internal Func<ParseResult, Task<int>>? Action => _action;

    public void SetAction(Func<ParseResult, int> action) =>
        _action = parseResult => Task.FromResult(action(parseResult));

    public void SetAction(Func<ParseResult, Task<int>> action) => _action = action;

    public ParseResult Parse(string[] args) => CommandLineParser.Parse(this, args);

    internal void RenderHelp(TextWriter writer, IReadOnlyList<Command> path) =>
        HelpRenderer.Render(this, path, writer);
}

public sealed class RootCommand : Command
{
    public RootCommand(string description) : base(string.Empty, description)
    {
    }
}

public sealed class ParseResult
{
    private readonly Dictionary<Option, object?> _optionValues;
    private readonly Dictionary<Argument, object?> _argumentValues;
    private readonly Command _matchedCommand;
    private readonly IReadOnlyList<Command> _commandPath;
    private readonly bool _requestedHelp;

    internal ParseResult(
        Command matchedCommand,
        Dictionary<Option, object?> optionValues,
        Dictionary<Argument, object?> argumentValues,
        List<ParseError> errors,
        IReadOnlyList<Command> commandPath,
        bool requestedHelp)
    {
        _matchedCommand = matchedCommand;
        _optionValues = optionValues;
        _argumentValues = argumentValues;
        _commandPath = commandPath;
        _requestedHelp = requestedHelp;
        Errors = errors;
    }

    public IReadOnlyList<ParseError> Errors { get; }

    public T? GetValue<T>(Option<T> option) =>
        _optionValues.TryGetValue(option, out var value) ? (T?)value : default;

    public T? GetValue<T>(Argument<T> argument) =>
        _argumentValues.TryGetValue(argument, out var value) ? (T?)value : default;

    public T? GetValue<T>(string name)
    {
        foreach (var pair in _optionValues)
        {
            if (string.Equals(pair.Key.Name, name, StringComparison.Ordinal))
            {
                return (T?)pair.Value;
            }
        }

        return default;
    }

    public int Invoke(InvocationConfiguration configuration)
    {
        if (_requestedHelp)
        {
            _matchedCommand.RenderHelp(configuration.Output ?? TextWriter.Null, _commandPath);
            return 0;
        }

        var action = _matchedCommand.Action;
        return action is null ? 0 : action(this).GetAwaiter().GetResult();
    }
}

public sealed record ParseError(string Message);

public sealed class InvocationConfiguration
{
    public TextWriter? Output { get; init; }
    public TextWriter? Error { get; init; }
    public TimeSpan? ProcessTerminationTimeout { get; init; }
}
