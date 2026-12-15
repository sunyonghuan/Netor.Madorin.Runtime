using System.Text.Json;
using Madorin.AI.Runtime.Tools.Abstractions;

namespace Madorin.AI.Runtime.Tools.Builtin;

public sealed partial class BuiltinFsToolExecutor : IToolExecutor
{
    private readonly IToolResultBlobStore? _blobStore;

    public BuiltinFsToolExecutor(IToolResultBlobStore? blobStore = null)
    {
        _blobStore = blobStore;
    }

    public bool CanExecute(string toolId) =>
        string.Equals(toolId, BuiltinToolRegistry.FileAttachToolId, StringComparison.Ordinal);

    public ValueTask<IPreparedToolExecution> PrepareAsync(
        ToolInvocation invocation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IPreparedToolExecution>(PrepareCore(invocation));
    }

    public async Task<ToolResult> ExecuteAsync(
        ToolInvocation invocation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        try
        {
            await using var prepared = await PrepareAsync(invocation, ct).ConfigureAwait(false);
            return await prepared.ExecuteAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException
            or ArgumentException
            or InvalidDataException
            or IOException
            or UnauthorizedAccessException)
        {
            return Failure(invocation, ex.Message);
        }
    }

    private FsPreparedExecution PrepareCore(ToolInvocation invocation)
    {
        if (!CanExecute(invocation.ToolId))
        {
            throw new InvalidOperationException("The file executor cannot execute this tool.");
        }

        var permission = invocation.PermissionContext
            ?? throw new UnauthorizedAccessException("A tool permission grant is required.");
        if (!string.Equals(permission.RunId, invocation.RunId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                "The tool permission grant belongs to another Run.");
        }

        using var document = JsonDocument.Parse(invocation.ArgumentsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Tool arguments must be a JSON object.");
        }

        var arguments = document.RootElement.Clone();
        var policy = new BuiltinFsPathPolicy(permission);
        return PrepareAttach(invocation, arguments, policy);
    }

    internal static string GetRequiredString(JsonElement arguments, string propertyName) =>
        GetOptionalString(arguments, propertyName)
        ?? throw new ArgumentException($"Tool argument '{propertyName}' must be a string.");

    internal static string? GetOptionalString(JsonElement arguments, string propertyName)
    {
        if (!arguments.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"Tool argument '{propertyName}' must be a string.");
        }

        return property.GetString();
    }

    private static ToolResult Failure(ToolInvocation invocation, string error) =>
        new(invocation.CallId, invocation.ToolId, false, Error: error);
}
