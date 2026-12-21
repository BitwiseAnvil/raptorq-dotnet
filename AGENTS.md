# AGENTS.md

Instructions for coding agents working in this repository.

## What this is

A C# implementation of the RaptorQ forward error correction code, RFC 6330, published as the
`RaptorQ` NuGet package. The RFC is the specification. When code and RFC disagree, the code is wrong.

## Ground rules

- If a file named `HANDOFF.md` exists in the repository root, read it before doing anything else. It
  is a local working note and is never committed.
- Correctness is proven by running the checks below, not by reading the code. Run them before you
  say a change works.
- Encoder output must keep matching the published test vectors byte for byte. A change that breaks
  the vector check is not acceptable, whatever else it improves.
- The library has no package dependencies. Do not add one.
- Do not commit test vector files, `dickens.txt`, or a copy of the RFC text. The checks download
  what they need.
- Public API names are permanent once a version is on nuget.org. Do not rename or remove public
  members without being asked to.

## Commands

```sh
dotnet build RaptorQ.slnx -c Release
dotnet test RaptorQ.slnx -c Release
dotnet run --project RaptorQ.TestVectorVerifier -c Release
```

The last command downloads the official test vectors on first use and checks every encoding symbol
against them.
