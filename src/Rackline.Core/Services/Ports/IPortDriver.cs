using Rackline.Models;

namespace Rackline.Services.Ports;

/// <summary>Everything a port driver needs about the device it talks to.</summary>
public sealed record PortContext(Device Device, CredentialProfile Cred, IfStat Port, Action<string> OnCert, Action<string> OnHostKey);

/// <summary>Outcome of a port change. <see cref="Saved"/> false = works now, but lost after the device restarts.</summary>
public sealed record PortApplyResult(bool Saved, string Message, IReadOnlyList<string> Notes);

/// <summary>Reads and changes the configuration of one physical port on one kind of device.</summary>
public interface IPortDriver
{
    Task<(PortConfig Config, PortCapabilities Caps)> ReadAsync(PortContext ctx, string ifName, CancellationToken ct);
    Task<PortApplyResult> ApplyAsync(PortContext ctx, string ifName, PortConfig before, PortConfig after, CancellationToken ct);
    /// <summary>Extra lines for the summary screen (what the change will do besides the plain diff).</summary>
    Task<IReadOnlyList<string>> PreviewNotesAsync(PortContext ctx, string ifName, PortConfig before, PortConfig after, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
}
