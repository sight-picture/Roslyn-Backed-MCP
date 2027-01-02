# ADR 0060: Fork ownership across server processes

Status: Accepted, 2027-01-01. Partially supersedes [ADR 0030](0030-retained-fork-storage-and-lifetime.md): its statement that no new cross-process lifetime protocol is introduced. Wire and public service signatures are unchanged.

## Context

Several stdio hosts can share one fork pool. Expiry and explicit cleanup excluded active work only inside their own process: the per-fork lock and the logical source registrations live in memory. A peer host could be admitted to a fork between another host's completion-marker scan and its delete, and lose the tree under a running build, test or fork-apply.

## Decision

Each in-process exclusion has an operating-system file twin in the fork's `.roslynmcp-fork-admission/` directory, taken next to it in the same order.

| File | Shared holder (waits) | Exclusive holder (never waits) |
|---|---|---|
| `ownership.lock` | Native admission | Expiry, cleanup |
| `source.lock` | Fork-apply source retention | Expiry, cleanup |

- Holds are taken on the outermost owned fork only. Every deletion target is an outermost owned fork, and a hold on each ancestor would stop nested fork directories from being renamed on Windows.
- A deleter takes the in-process lock, then `ownership.lock`, scans completion markers, takes `source.lock`, reserves, then deletes. Deleters never wait, so the order cannot deadlock.
- A waiter rechecks that the fork's `config.json` still exists on every attempt. A deleter removes the configuration before it releases its holds, and releases them before it unlinks the last hold file.
- A fork is created with both files, so taking a hold on it writes nothing. A fork made by an earlier release gets each file on first use, including by a request that is then refused.
- The files are not ownership evidence: a fork without them stays recognized.
- Two files, not one: a retained source must still report as a retained source, not as active native work. Existing warning text, conditions and precedence are unchanged.
- The operating system releases a hold when its process exits. Completion markers still retain a fork after a crashed or uncertain native invocation.

## Rejected

A persistent source-retention marker, which would keep a fork after a crash and make released hosts respect retention: a crash would then leave forks that never expire.

## Residual risk and effects

- Hosts from earlier releases take no holds and ignore them. Such a host can still delete a fork that a newer host is using. The operator accepted this on 2027-01-01; update every host that shares a pool.
- Windows refuses to rename a directory that contains an open file. While an admission or fork-apply from a fork runs, the outermost fork directory cannot be renamed, and neither can any directory above it.
- A hold file belongs to the outermost owned fork, which can lie outside a sanctioned root narrowed to a directory inside that fork.
- On Unix, a host with `DOTNET_SYSTEM_IO_DISABLEFILELOCKING` set, or a fork pool on a file system without `flock`, keeps the previous in-process-only behavior.

## Migration

None required. Forks from earlier releases stay readable and expirable.
