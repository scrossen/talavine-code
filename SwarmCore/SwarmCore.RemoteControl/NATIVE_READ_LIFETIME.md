# Native desktop read lifetime

Production desktop compositions use a `NativeDesktopReadOwner` outside the
service-provider/workspace lifetime. `OwnedDesktopAutomation` is a non-owning
lease over that owner. AppState, the Code CLI, and the standalone remote-control
console supply explicit owners. The AppKit host binds its main-queue dispatcher when creating that outer owner,
so each replacement native adapter retains the same UI mutation routing across
workspace reloads. Generic platform registrations use one unkeyed
process owner. A custom native factory requires an explicit owner; registering
a raw custom `IDesktopAutomation` directly retains that adapter's own contract.

The owner admits at most one native read or retirement at a time, serializes
mutation admission against it, and creates the native adapter on its owned read
worker. Reads receive copied query/primitive arguments and return copied results.
Session aliases, statistics, action progress, permission callbacks and result
formatting stay on the caller. An expired inner's native caches may still change
while its original read finishes; that inner is permanently retired before any
replacement is created.

The default read consumption deadline is five seconds. SetValue applies a
shared monotonic budget within each read phase, including initial resolution,
identity refresh, foreground proof, focused-control proof, and value readback.
These phase budgets are not a one-second deadline for the complete SetValue
command. Individual native COM/AX calls, admitted mutations, native event delivery
and native disposal do not have a hard completion guarantee.

Expiry or cancellation returns to the caller while retaining the exact original
read and adapter. Later reads and every mutating lease entry point fail closed
before native queues/locks while that work or cleanup remains pending. The
original worker captures completion or exception and disposes the same inner
after the native call returns. Disposal of a lease cancels only its reads;
disposal of the outer owner requests retirement without waiting synchronously.
A blocked or failed retirement keeps the slot quarantined. It does not start a
replacement worker or claim successful reclamation.

After successful retirement, input still requires a fresh explicit successful
control observation. Failed Inspect/Find calls, automatic action resolution,
late results, canceled/disposed observations and an expired observation budget
cannot rearm input. Instance tokens include owner identity and generation so
reused native IDs cannot bind an old session alias to a new adapter.

Windows bulk UIA reads stay on the original MTA queue rather than abandoning a
nested Task.Run. Queue cleanup and input-monitor shutdown remain owned through
completion. macOS AX calls remain synchronous inside the owned read; per-call AX
timeouts do not establish an overall native completion bound.

This protocol covers the platform factory and standalone
`IDesktopAutomation`/RemoteControlSession path. It does not establish the same
fence for separate browser/legacy computer transports or raw native adapters.
Deterministic tests cover blocked reads, original UIA queue cleanup, cancellation,
lease/provider recreation, observation admission and session effect receipts.
Those tests do not certify real Windows COM, macOS AX, native input delivery or
installed-artifact behavior; native acceptance remains separate.
