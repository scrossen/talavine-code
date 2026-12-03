using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Default wall-clock and native desktop power snapshot. Hosts may supply richer idle signals.
/// </summary>
public sealed class DefaultSystemActivitySignal : ISystemActivitySignal
{
    public SystemActivitySnapshot Current() =>
        new(
            Now: DateTimeOffset.Now,
            IdleFor: null,
            Power: LocalInferencePowerPolicy.ReadPowerSource(),
            UserActive: true);
}
