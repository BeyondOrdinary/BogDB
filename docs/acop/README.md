# ACOP has moved

The Agentic Code Orchestration Protocol specification is no longer
maintained in this repository. It now lives at:

**https://acop.ai** — specification and resolvable schemas
**https://github.com/bojake/ACOP** — source, issues, change history

That repository contains the core protocol, the HTTP+JSON binding, the
JSON Schemas, the conformance fixtures, and the orchestration and
compliance extensions.

## Why it moved

ACOP is intended to be implementable by anyone, not only by BogDB. Keeping
the specification inside an implementation repository made it look like a
BogDB feature rather than a vendor-neutral protocol, and made it awkward to
version the spec independently of the implementation.

## What lives where now

| Concern                                        | Location |
| ---------------------------------------------- | -------- |
| Protocol semantics, schemas, fixtures          | [bojake/ACOP](https://github.com/bojake/ACOP) |
| Resolvable schema `$id` URIs                   | https://acop.ai/schemas/ |
| Write-side reference implementation            | [`BogDb.Acop.Mcp.Server`](../../BogDb.Acop.Mcp.Server) |
| Read-side orchestration state                  | [`BogDb.Mcp.Server`](../../BogDb.Mcp.Server) |

The implementations in this repository are **not normative**. Where BogDB
and the specification disagree, the specification is correct and BogDB has
a bug.

## Pinning a spec version

BogDB targets **ACOP core v1.0**. The specification versions independently
of this repository, so check the ACOP
[CHANGELOG](https://github.com/bojake/ACOP/blob/main/CHANGELOG.md) before
assuming a newer spec revision is compatible with the adapters here.
