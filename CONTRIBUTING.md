# Contributing to JARVIS

Start with a task a Windows user can reproduce. For example, when testing a disk comparison, specify the drives requested and how you checked the answer.

## Reproduce a problem

Include the Windows version, build or commit, input method, exact synthetic command, expected result and observed result. If speech is involved, include a redacted transcript and the intended words. Keep personal files, audio and full logs private.

## Prepare a change

1. Follow the request through the [relevant modules](backend/src/). Look for an existing handler, fixture or test before adding one.
2. Use temporary files and disposable windows. Keep personal accounts and live provider keys out of fixtures.
3. Show how the change affects both the intended action and a nearby boundary, such as an ambiguous target or denied request.
4. Run the affected tests. When a change crosses module boundaries, include the integration coverage and describe what you actually executed.

For a full solution check in a suitable Windows test environment, run

```powershell
dotnet test backend/JARVIS.slnx -c Release
```

Report skipped and environment-dependent tests separately. For UI changes, describe the visible result as well as the application response.

## Before sharing

Review the diff for local settings, secrets, databases, recordings, build outputs and private paths. For a suspected security issue, follow the [private reporting guidance](SECURITY.md).

## Build the Windows packages

In a fresh Windows checkout with the .NET 10 SDK, .NET Framework 4.8 targeting pack and PowerShell, run `powershell.exe -NoProfile -File .\backend\build-package.ps1`. The script replaces previous package outputs under `backend/dist`. It builds a self-contained x64 ZIP and a per-user installer using Inno Setup. Test setup with a disposable Windows profile before distributing the packages.
