using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CFIL.Domain;
using CFIL.Simulation;

namespace CFIL.Infrastructure;

public sealed class InfrastructureReliabilityProcess : IInfrastructureObserver, IInfrastructureReliabilityRead, IInfrastructureRisk, IAsyncDisposable
{
    private readonly string python;
    private readonly string directory;
    private readonly string runnerScript;
    private readonly string database;
    private readonly ChargingPark[] parks;
    private readonly ParkInfrastructure[] topology;
    private readonly ReliabilityOptions options;
    private readonly int seed;
    private readonly StreamWriter executed;
    private readonly StreamWriter observations;
    private readonly StreamWriter frames;
    private readonly StreamWriter exceptions;
    private readonly StreamWriter diagnostic;
    private readonly PriorityQueue<InfrastructureObservation, (long Available, long Order)> pending = new();
    private readonly Dictionary<string, (int Delay, int Tier)> visits = new(StringComparer.Ordinal);
    private Process? process;
    private Task? errors;
    private ReliabilityFrame? cached;
    private long lastPolledAt = -1;
    private long ordinal;
    private long watermark;
    private long recorded;
    private long sampledOut;
    private long movementOnly;
    private int restarts;
    private int maximumPending;
    private double maximumBarrierSeconds;

    public InfrastructureReliabilityProcess(string python, string runnerScript, string directory, ChargingPark[] parks,
        ParkInfrastructure[] topology, ReliabilityOptions options, int seed)
    {
        this.directory = directory;
        this.python = python;
        this.runnerScript = runnerScript;
        this.parks = parks;
        this.topology = topology;
        this.options = options;
        this.seed = seed;
        options.Validate();
        database = Path.Combine(directory, "reliability.sqlite");
        executed = Create("infrastructure-execution.jsonl");
        observations = Create("infrastructure-observations.jsonl");
        frames = Create("infrastructure-snapshots.jsonl");
        exceptions = Create("infrastructure-exceptions.jsonl");
        diagnostic = Create("reliability.stderr.log");
        diagnostic.AutoFlush = true;
    }

    private StreamWriter Create(string name) =>
        new(new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));

    private static Task Write<T>(StreamWriter writer, T row, CancellationToken ct) =>
        writer.WriteLineAsync(JsonDefaults.Serialize(row).AsMemory(), ct);

    private uint Random(string purpose, string id) => BinaryPrimitives.ReadUInt32LittleEndian(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{seed}/infrastructure/{purpose}/{id}")));

    public async Task RecordAsync(InfrastructureActivity activity, CancellationToken ct)
    {
        await Write(executed, activity, ct);
        recorded++;
        var source = activity.Observation;
        var (delay, tier) = (0, 2);
        if (source.VisitId is { } id)
        {
            if (!visits.TryGetValue(id, out var visit))
            {
                var rate = source.VehicleClass == "Truck" ? options.Settings.TruckCoveragePerMille : options.Settings.CarCoveragePerMille;
                var coverage = Random("coverage", id) % 1000;
                var jitter = Random("delay", id) % (uint)(options.Settings.ObservationJitterSeconds + 1);
                visit = (options.Settings.ObservationDelaySeconds + (int)jitter, coverage >= rate ? 0 :
                    Random("movement-only", id) % 1000 < options.Settings.MovementOnlyPerMille ? 1 : 2);
                visits.Add(id, visit);
            }
            (delay, tier) = visit;
            if (source.Kind == "VISIT_COMPLETED") visits.Remove(id);
        }
        if (tier == 0 || tier == 1 && source.Kind is not ("VISIT_STARTED" or "APPROACHED" or "RELEASED" or "VISIT_COMPLETED"))
        {
            sampledOut++;
            return;
        }
        if (tier == 1)
        {
            movementOnly++;
            source = source with { Result = source.Kind == "VISIT_COMPLETED" ? "MOVED_ON" : null, EnergyKwh = null, PaymentRoute = null };
        }
        // A shared delay per visit preserves order within the visit without
        // inventing missing classifications. Other vehicles can arrive earlier.
        pending.Enqueue(source, (source.ObservedAtMs + delay * 1000L, ++ordinal));
        maximumPending = Math.Max(maximumPending, pending.Count);
        if (pending.Count > 8192) throw new InvalidDataException("Infrastructure observation buffer exceeds its bound.");
    }

    public async Task AdvanceAsync(long now, CancellationToken ct)
    {
        if (now % (options.Settings.SnapshotSeconds * 1000L) == 0 || pending.Count >= 512)
            await GetFrameAsync(now, ct);
    }

    public async Task<ReliabilityFrame?> PollFrameAsync(long now, CancellationToken ct)
    {
        // The clock holds here. Query on scheduled snapshots or when another
        // delivery is due. A park decision may also have advanced the shared
        // frame after the previous poll, so account for that delivery too.
        if (!(cached?.TimeMs > lastPolledAt || pending.TryPeek(out _, out var next) && next.Available <= now)) return null;
        var frame = await GetFrameAsync(now, ct);
        lastPolledAt = frame.TimeMs;
        return frame;
    }

    public async Task<ReliabilityFrame> GetFrameAsync(long now, CancellationToken ct)
    {
        if (cached?.TimeMs == now && (!pending.TryPeek(out _, out var current) || current.Available > now))
            return cached;
        var timer = Stopwatch.StartNew();
        var batch = new List<AvailableInfrastructureObservation>(512);
        while (pending.TryPeek(out var item, out var priority) && priority.Available <= now)
        {
            pending.Dequeue();
            var available = new AvailableInfrastructureObservation(++watermark, priority.Available, item);
            await Write(observations, available, ct);
            batch.Add(available);
            if (batch.Count == 512 && pending.TryPeek(out _, out var following) && following.Available <= now)
            {
                await CommitFrame(priority.Available, batch, ct);
                batch.Clear();
            }
        }
        await CommitFrame(now, batch, ct);
        maximumBarrierSeconds = Math.Max(maximumBarrierSeconds, timer.Elapsed.TotalSeconds);
        return cached!;
    }

    private async Task CommitFrame(long at, IReadOnlyList<AvailableInfrastructureObservation> records, CancellationToken ct)
    {
        await observations.FlushAsync(ct);
        await executed.FlushAsync(ct);
        var request = new { operation = "frame", at, records };
        ReliabilityFrame reply;
        try
        {
            if (process is null) await Start(ct);
            reply = await Request<ReliabilityFrame>(request, ct);
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            await Stop();
            restarts++;
            await Start(ct);
            // Same request and source sequence. The worker may have died
            // after COMMIT; SQLite returns the original reply in that case.
            reply = await Request<ReliabilityFrame>(request, ct);
        }
        var expected = records.Count == 0 ? cached?.Watermark ?? 0 : records[^1].Sequence;
        if (reply.TimeMs != at || reply.Watermark != expected || reply.ModelRevision != expected ||
            reply.Entities.Any(e => e.EvidenceCutoff != at || e.LastEvidenceAvailableAt > at ||
                !double.IsFinite(e.ReliabilityScore) || e.ReliabilityScore is < 0 or > 1))
            throw new InvalidDataException("Invalid causal reliability reply.");
        await Write(frames, reply, ct);
        foreach (var item in reply.Exceptions) await Write(exceptions, item, ct);
        await frames.FlushAsync(ct);
        await exceptions.FlushAsync(ct);
        cached = reply;
    }

    private async Task Start(CancellationToken ct)
    {
        var start = new ProcessStartInfo(python) { RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
        start.ArgumentList.Add("-u");
        start.ArgumentList.Add(runnerScript);
        start.ArgumentList.Add("--db");
        start.ArgumentList.Add(database);
        process = Process.Start(start) ?? throw new IOException("Cannot start reliability provider.");
        var started = process;
        errors = Task.Run(async () =>
        {
            while (await started.StandardError.ReadLineAsync() is { } line) await diagnostic.WriteLineAsync(line);
        }, CancellationToken.None);
        var initialization = new { operation = "initialize", topology = topology.Select(p => new { p.ParkId, p.Ports }).ToArray(),
            options.Settings, mode = options.Arm == ReliabilityArm.R1 ? "RULE" : "LEARNED", sequences = true };
        var reply = await Request<JsonElement>(initialization, ct);
        var persisted = reply.GetProperty("watermark").GetInt64();
        if (persisted < (cached?.Watermark ?? 0) || persisted > watermark)
            throw new InvalidDataException("Reliability checkpoint watermarks diverged.");
    }

    private async Task<T> Request<T>(object value, CancellationToken ct)
    {
        var worker = process ?? throw new IOException("Reliability provider is unavailable.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await worker.StandardInput.WriteLineAsync(JsonDefaults.Serialize(value).AsMemory(), limit.Token);
            await worker.StandardInput.FlushAsync(limit.Token);
            var line = await worker.StandardOutput.ReadLineAsync(limit.Token) ?? throw new IOException("Reliability provider closed its pipe.");
            if (line.Length > 4_000_000) throw new InvalidDataException("Reliability response exceeds its bound.");
            using var document = JsonDocument.Parse(line);
            if (!document.RootElement.GetProperty("ok").GetBoolean())
                throw new InvalidDataException(document.RootElement.GetProperty("error").GetString());
            return JsonDefaults.Deserialize<T>(document.RootElement.GetProperty("result").GetRawText());
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new IOException("Reliability provider timed out.", ex);
        }
    }

    public async Task<InfrastructureRiskDecision> AssessAsync(PlanProposal proposal, Vehicle vehicle, FleetEconomicProfile fleet,
        EconomicOption[] economicOptions, string? economicSelection, string economicReason, EconomicOptions economicRules,
        PlanningOptions planning, CancellationToken ct)
    {
        var frame = await GetFrameAsync(proposal.Context.TimeMs, ct);
        return InfrastructureRiskRules.Assess(proposal, vehicle.Definition, fleet, economicOptions, economicSelection,
            economicReason, economicRules, planning, parks, topology, options, frame);
    }

    public async Task CompleteAsync(long now, CancellationToken ct)
    {
        var frame = await GetFrameAsync(now, ct);
        await JsonDefaults.WriteAsync(Path.Combine(directory, "reliability-report.json"), new
        {
            version = options.Settings.Version, options.Arm, frame.TimeMs, frame.Watermark, recorded, sampledOut,
            movementOnly, beyondHorizon = pending.Count, restarts, maximumPending, maximumBarrierSeconds,
            snapshotsHash = HashOpen("infrastructure-snapshots.jsonl"),
            observationsHash = HashOpen("infrastructure-observations.jsonl"),
            exceptionHash = HashOpen("infrastructure-exceptions.jsonl")
        }, ct);
    }

    private string HashOpen(string file)
    {
        using var source = new FileStream(Path.Combine(directory, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexStringLower(SHA256.HashData(source));
    }

    private async Task Stop()
    {
        if (process is null) return;
        if (!process.HasExited)
        {
            try { process.StandardInput.Close(); } catch (IOException) { }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        }
        await process.WaitForExitAsync();
        if (errors is not null) await errors;
        process.Dispose();
        process = null;
    }

    public async ValueTask DisposeAsync()
    {
        await Stop();
        await diagnostic.DisposeAsync();
        await executed.DisposeAsync();
        await observations.DisposeAsync();
        await frames.DisposeAsync();
        await exceptions.DisposeAsync();
    }
}
