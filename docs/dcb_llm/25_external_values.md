# External Values

> **Navigation**
> - [Core Concepts](01_core_concepts.md)
> - [MultiProjection](04_multiple_aggregate_projector.md)
> - [Materialized View Basics](20_materialized_view.md)
> - [Unsafe Window Materialized Views](21_unsafe_window_materialized_view.md)
> - [External Values](25_external_values.md) (You are here)

## What problem does this solve?

A delivery instruction may contain personal data. Keep the text in a deletable store and put only an
opaque reference in the event. Deleting the value makes the text unavailable to future reads without
rewriting history. With crypto shredding, destroy the key instead. Either way, projections that already
copied the text need a deletion event to clear it.

## Concepts and contract

An `ExternalValueRef` pairs two nonempty strings. The event payload declares every reference it needs
through `IReferencesExternalValues.GetExternalValueRefs()`. This example tracks one instruction.

```csharp
using System.Collections.Generic;
using System.Text.Json;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;

var reference = new ExternalValueRef(ProviderName: "notes", Id: "n-42");
var json = JsonSerializer.Serialize(reference);
var restored = JsonSerializer.Deserialize<ExternalValueRef>(json);

public record NoteSet(ExternalValueRef Note) : IEventPayload, IReferencesExternalValues
{
    public IEnumerable<ExternalValueRef> GetExternalValueRefs() => [Note];
}

public record NoteDeleted : IEventPayload;
```

The provider's `ProviderName` selects the store. Its `GetAsync(string id, CancellationToken cancellationToken)`
returns `ValueTask<ExternalValue>`. Use `ExternalValue.Present(utf8Text)` for a string or
`ExternalValue.Present(bytes)` for `ReadOnlyMemory<byte>`. Check `IsPresent` before reading `Bytes`.
Even empty bytes can be present. `ExternalValue.Absent` means the value is known to be gone or nonexistent.

The `IExternalValueProvider` contract says:

> Values under an id are immutable. Return Absent only for confirmed deletion or nonexistence
> established by a strongly consistent read or tombstone. All other failures, including store outages, timeouts and eventual
> consistency misses, must throw ExternalValueUnavailableException. Providers own caching and batching.

For `GetManyAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken)`:

> Fetches distinct ids concurrently and returns every id. Overrides may batch requests.
> An id missing from an overridden result is treated by callers as Unavailable, never Absent.

Include an explicit `Absent` entry for each confirmed miss. On failure throw
`new ExternalValueUnavailableException(reference, innerException)`. Invalidate cached copies on deletion.

### Crypto shredding

`ExternalValueCrypto.Encrypt(keyId, key, plaintext)` uses AES-256-GCM with a 32-byte key and returns
`EncryptedExternalValue(KeyId, Nonce, Ciphertext, Tag)`. If the event carries this envelope, declare
`ExternalValueCrypto.KeyRef(keyProviderName, value)` in its references. In the projector,
`ExternalValueCrypto.TryDecrypt(accessor, keyProviderName, value, out var plaintext)` returns
`false` with empty output for an absent key. Authentication failures throw. Encryption and decryption
require AES-GCM support and are unsupported on browser/WASM.

## Writer responsibilities

The application owns the write store. Sekiban supplies the read contract.

1. Store the value or key **before** appending the referencing event. Give each changed value a fresh id.
2. Use the same consistency tag for references and deletion of the same subject and generation.
   Reject new references to a deleted generation.
3. **Append the deletion event first.** After it commits, delete the value or the applicable keys.
   Retry cleanup idempotently so a crash between the two steps leaves recoverable work. Each retry must
   target the original `KeyId` (or subject generation) recorded by the deletion, never "all keys of the
   subject": if the subject received a new key before the retry, deleting by subject would destroy the
   new generation's key.
4. For a new generation allocate fresh ids and keys. A `KeyId` always identifies one immutable key.
   Never reuse a deleted id, even for the same subject.

## Registering providers

Use either overload per provider. Here the application supplies a store method and a separate
`KeyProvider` class implementing `IExternalValueProvider` with a different name.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.ExternalValues;

services.AddSekibanDcbExternalValueProvider(providerName: "notes", getAsync: store.GetAsync);
services.AddSekibanDcbExternalValueProvider<KeyProvider>();
```

The delegate is a `Func<string, CancellationToken, ValueTask<ExternalValue>>`. Registering the same
delegate provider name twice throws `InvalidOperationException` at registration. The generic overload
has no such check. Both register singleton providers. The default `IExternalValueProviderRegistry`
rejects duplicate names when constructed (ordinal comparison). It exposes `ProviderNames`,
`TryGet(providerName, out provider)` and `Get(providerName)`, which throws `KeyNotFoundException` for an unknown name.

For a directly constructed actor, resolve the registry from the configured service provider:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.ExternalValues;

var options = new GeneralMultiProjectionActorOptions
{
    ExternalValueProviders = serviceProvider.GetRequiredService<IExternalValueProviderRegistry>()
};
var actor = new GeneralMultiProjectionActor(domainTypes, NoteState.MultiProjectorName, options);
```

A value-using actor throws `InvalidOperationException` without a registry. The native Orleans host
factory fills an unset option from DI for these projectors. Classic and unsafe-window materialized
view hosts also resolve the registry from DI. Register providers on every host that runs the projection.

## Multi-projections

### Implement and register the projector

`IExternalValueProjector` is a marker. Implement `IMultiProjectorWithExternalValues<T>` and use the
six-argument `Project`. The five-argument path is unsupported. This WithoutResult example returns
`T`. WithResult returns `ResultBox<T>` and bridges to `ICoreMultiProjectorWithExternalValues<T>`.

```csharp
using System.Collections.Generic;
using Sekiban.Dcb;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Tags;

public record NoteState : IMultiProjectorWithExternalValues<NoteState>
{
    public string? Text { get; init; }
    public static string MultiProjectorName => "NoteState";
    public static string MultiProjectorVersion => "1";
    public static NoteState GenerateInitialPayload() => new();

    public static NoteState Project(NoteState payload, Event ev, List<ITag> tags,
        DcbDomainTypes domainTypes, SortableUniqueId safeWindowThreshold,
        IExternalValueAccessor externalValues) => ev.Payload switch
    {
        NoteSet e => new() { Text = externalValues.GetString(e.Note) },
        NoteDeleted => new(),
        _ => payload
    };
}
```

Register on the `SimpleMultiProjectorTypes` instance passed to `DcbDomainTypes` as `multiProjectorTypes`.
The generic method requires a public parameterless constructor. Ordinary `RegisterProjector` rejects
value-using projectors. Combining external values with `ICustomSerializedProjector` is also rejected.

```csharp
using Sekiban.Dcb.Domains;

var projectors = new SimpleMultiProjectorTypes();
projectors.RegisterProjectorWithExternalValues<NoteState>();
```

### Preparation and deletion equivalence

The actor deduplicates and orders the batch, collects distinct references, checks all provider names,
then calls `GetManyAsync` per provider before applying events. An unknown provider is a configuration
fault. Each event sees only its own declarations, even if another event fetched the same id.
`IExternalValueAccessor.Get(reference)` is synchronous and performs no I/O. Undeclared access throws
`InvalidOperationException`. For absence, `GetString(reference)` returns null and `GetJson<T>(reference)`
returns the default for `T`. For trimming or native AOT pass `JsonTypeInfo<T>` as the second argument.

Keep projection deterministic for the supplied inputs. Use opaque event fields for identity and routing.
Handle absence on every replay. The deletion event must clear the text and all derived copies even
while the provider still returns it. **Deletion equivalence** means that replay through deletion must
produce the same final state whether the deleted references were present or absent from the start.
For example, a running total of note lengths would also need to be corrected on deletion.

**Never let a value decide how later events apply.** Use external values only for fields you store,
show, filter or sort. If a later event's effect depends on a value (for example, applying a status
change only when a note is present), replay after deletion produces a different state from the
original history, and deletion equivalence breaks.

### Unavailable and recovery

If preparation cannot fetch a value, the actor throws `ExternalValueUnavailableException` before
applying the batch. It remembers the failure and blocks further application and snapshot persistence.
Existing state may still be readable and stale. A custom host must replace the actor and restore or
replay. The in-memory runtime discards a cached actor requiring reload on lookup and replays the event store.

In Orleans, `Sekiban.Dcb.Orleans.Grains.MultiProjectionGrain` serializes application, pauses catch-up
and schedules a reload. It restores a fresh host from the latest durable snapshot for that projector
version and catches up from the event store. Without a snapshot it starts empty. **Three consecutive
failures opening or restoring the same snapshot position** trigger a full rebuild. A change of position
resets the count. Three provider outages alone do not trigger this rule. If the durable checkpoint
slot is tombstoned, the grain switches to a full rebuild immediately.

**Safe window.** The grain assumes deliveries at or before the durable snapshot position are already
included, even after restore clears processed ids. Size the safe window to cover commit delays and
clock skew. A genuine late commit behind that boundary falls outside the guarantee and requires a
compensating rebuild.

## Snapshots and deletion

A snapshot taken before deletion can still contain plaintext. Verify that current state reflects the
deletion and persist a clean snapshot. Retiring old versions alone leaves the current version intact.
Use `SnapshotPruner` during a maintenance window with writers, readers and builders stopped.

```csharp
using Sekiban.Dcb.Snapshots;

var inventory = await SnapshotPruner.ListSnapshotsAsync(store);
```

1. Inspect each store's inventory. Resolve any `Undecodable` entries before proceeding.
2. Call `SnapshotPruner.DeleteRetiredProjectorVersionsAsync(store, currentVersions)` with a map from
   projector name to current version. It deletes other versions only for names in the map.
3. Call `SnapshotPruner.DeleteUnreferencedBlobsAsync(request)` with a `SnapshotBlobPruneRequest`.
   Include every store and service id sharing the container in `Stores`, with the writers' JSON options.
   Supply an `IBlobStorageSnapshotMaintenance` accessor in `Accessor`, `KnownProjectorNames`, a positive
   `GracePeriod` and `WritersStopped = true`. Explicitly set `DryRun = true` (default false).
4. Review `Candidates` before repeating with `DryRun = false`. The pruner rechecks references and passes
   each listed ETag to `DeleteAsync`. Azure honors If-Match. S3 ignores it. Check `Outcome`, `DeletedKeys`
   and `MissingKeys`. Restore missing referenced blobs before resuming. Clean up other nodes' caches
   and retained storage versions separately.

## Testing

Use `Sekiban.Dcb.Core.Testing` with synthetic data. The provider and replay helper are in
`Sekiban.Dcb.Testing`. The helper takes a value map independently of the provider.

```csharp
using System.Collections.Generic;
using Sekiban.Dcb.ExternalValues;
using Sekiban.Dcb.Testing;

var provider = new InMemoryExternalValueProvider("notes");
var value = ExternalValue.Present("Leave at gate");
provider.Set(reference.Id, value);
var present = await provider.GetAsync(reference.Id, default);
provider.Delete(reference.Id);
var absent = await provider.GetAsync(reference.Id, default);
var reads = provider.ReadCount; // 2
provider.SetUnavailable(true);

ExternalValueDeletionEquivalence.AssertEquivalent<NoteState>(
    events, deletionEvent, [reference],
    new Dictionary<ExternalValueRef, ExternalValue> { [reference] = value },
    domainTypes, NoteState.GenerateInitialPayload, NoteState.Project);
```

The next provider read throws until `SetUnavailable(false)`. Supply the history before deletion as
`events` and the deletion event separately. The helper appends it on both passes and compares canonical
JSON. On the second pass deleted references resolve to `Absent` throughout, including on the deletion
event. Missing test values are unavailable. The example passes delegates for WithoutResult.
For a core-compatible projector omit both delegates.

## Materialized views

Both interfaces are in `Sekiban.Dcb.MaterializedView`. Both accept every declared reference by
default. Override `UsesExternalValue` to filter them.

- [Classic views](20_materialized_view.md) opt into prefetch before opening the apply connection with
  `IMvExternalValueProjector`. Read `IMvExternalValueContext.Values` in native apply and issue the SQL
  needed to remove or redact data on deletion.
- [Unsafe-window views](21_unsafe_window_materialized_view.md) implement
  `IUnsafeWindowMvExternalValueProjector<TRow>`. The deletion event must produce
  `UnsafeWindowMvApplyOutcome.Erase` or a redacted `Upsert` even when the value is present.
  **Never use `Delete`** with these projectors. It retains business columns.
  `Erase` removes live rows and leaves a tombstone. Keep keys opaque and upgrade all hosts before
  using it. Rolling back to runners that ignore tombstones is unsupported.

## Limits and operations

- Set provider timeouts. Orleans reload and MV retry delays double from 1 second up to 60 seconds.
  Unsafe-window retries use the idle delay, and the Orleans `MaterializedViewGrain` uses its `PollInterval`,
  as a minimum. Watch restore and provider warnings.
  Exception messages can contain ids. Keep personal data out of ids and logs.
- Custom actor hosts must promote buffered events and compact history to release retained values.
- Value-using multi-projectors cannot use payloads that implement `IDualStateAccessor`,
  `ISafeAndUnsafeStateAccessor<>` or `IMutatesProjectionInput`; the actor rejects them with
  `NotSupportedException`.
- [Unsafe-window promotion](21_unsafe_window_materialized_view.md) reads values under the key lock
  inside the write transaction. SQLite holds the database writer lock.
- Deleting an external value leaves embedded event data, backups, database logs and old row versions
  untouched. Plan separate retention and cleanup for those copies.
