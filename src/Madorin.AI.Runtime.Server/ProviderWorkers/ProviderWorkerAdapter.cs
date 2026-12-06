using System.Runtime.CompilerServices;
using Madorin.AI.Runtime.Contracts;
using Madorin.AI.Runtime.Providers.Abstractions;
using Madorin.AI.Runtime.Providers.WorkerHost;

namespace Madorin.AI.Runtime.Server.ProviderWorkers;

public sealed class ProviderWorkerAdapter(
    ProviderWorkerProcess process,
    ProviderConnectionConfig connection) : IRuntimeProviderAdapter, IRuntimeProviderModelCatalogSource, IProviderRequestSizeLimit
{
    private readonly ProviderWorkerProcess _process =
        process ?? throw new ArgumentNullException(nameof(process));
    private readonly ProviderConnectionConfig _connection =
        connection ?? throw new ArgumentNullException(nameof(connection));

    public string ProviderId => _connection.ProviderId;

    public string? GetSizeViolation(RuntimeProviderRequest request)
    {
        var projected = ProviderRequestCompatibilityProjector.Project(request, this);
        var frame = ProviderWorkerProcess.CreateInvokeFrame(_connection, projected with
            { InternalRequestId = projected.InternalRequestId ?? new string('0', 32) }, new string('0', 32));
        var length = ProviderWorkerFrameCodec.GetSerializedLength(frame);
        return length > ProviderWorkerIpc.MaxFrameLength ? $"Worker frame {length}/{ProviderWorkerIpc.MaxFrameLength} bytes" : null;
    }

    /// <summary>
    /// 优先用连接配置；否则用 Worker hello.ok 协商能力。
    /// 二者皆空时不能回落成全 false，否则会把 DeepSeek reasoning 等真实能力误判掉。
    /// </summary>
    public ProviderCapabilities Capabilities =>
        _connection.Capabilities
        ?? _process.NegotiatedCapabilities
        ?? new ProviderCapabilities(
            Streaming: true,
            ToolCalling: true,
            Reasoning: true,
            Usage: true);

    public IReadOnlyList<ProviderModel> Models =>
        ProviderConnectionModels.Resolve(_connection, _process.NegotiatedModels);

    public async IAsyncEnumerable<RuntimeProviderEvent> CompleteStreamingAsync(
        RuntimeProviderRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await foreach (var providerEvent in _process
            .InvokeAsync(_connection, request, ct)
            .ConfigureAwait(false))
        {
            yield return providerEvent;
        }
    }

    public async ValueTask<ProviderCapabilityProbeResult> ProbeCapabilitiesAsync(
        CancellationToken ct = default)
    {
        await _process.EnsureReadyAsync(ct).ConfigureAwait(false);
        return ProviderCapabilityProbe.FromDeclared(
            Capabilities,
            _connection.ConfigurationVersion ?? "1");
    }

    public async ValueTask<IReadOnlyList<ProviderModel>> FetchModelsAsync(
        CancellationToken ct = default)
    {
        await _process.EnsureReadyAsync(ct).ConfigureAwait(false);
        return Models;
    }

    public Task ValidateCapabilitiesAsync(ContentBlock[] input, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(input);
        return Task.CompletedTask;
    }
}
