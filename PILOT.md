# PILOT.md

What a plane can and cannot do in this repo. The node quotes this page whole into the planner, worker and reviewer
briefs, so it stays short. `CLAUDE.md` holds the protocol, what was measured on which body, and the architecture; this
page holds only what a flight needs to plan, build, check and land.

## Flight code

This repo's flights are coded `FCS` and the issue number: the flight on issue 65 is `FCS65`, on branch `flight/fcs65`.
A further flight on the same issue takes a letter, a to e (`FCS65a`).

## What a plane can and cannot do

- A plane is a git worktree at `<repo>/.claude/worktrees/<code>` on `flight/<code>`. Work and commit only there. Do not
  push, open a PR or merge; the controller lands the flight. Leave nothing uncommitted, and put scratch output
  outside the plane.
- **A plane has no camera and validates nothing on one.** It never runs `FC.SDK.Sample`, `FC.SDK.Diagnostics`, the
  viewer's connect or a `.camscript` against a body, even when one is plugged in: it may be the owner's session. What a
  change does on a real body is not known until the owner has tried it: the report says so in those words, names the
  command and the body to try, and never says a change "works".
- **What a plane leaves alone:** anything whose answer is the camera's. Name the question in the report and stop. Never
  guess a property code or a Custom Function id: a code comes from libgphoto2's `ptp.h` or a capture recorded in `docs/`,
  and the change quotes the line.
- What a plane can prove: the raw decoders (`FC.SDK.Raw`), the wire formats, the command gate, the script parser and
  runner over a fake camera, and a binding change that can be read off the code.
- Sibling clones are not yours, and a plane cannot see them. `UseLocalSiblings` looks for `Codecs`, `DIR.Lib`,
  `SdlVulkan.Renderer` and `AppShell` beside the repo (`UseLocalUsbLib` for `USB.Lib`), which from a plane is
  `.claude/worktrees/`, where none lives. So a plane restores the pinned packages, as CI does. A change one of them must
  make is its own flight in that repo:
  `pilot follow-up <owner/name> --title ...`, never `gh issue create`.
- Its consumer, `tianwen`, cannot be built from a plane: a change's effect on it is named in the report, not checked.
- No display is reachable from a plane. The viewer is built, not run.
- Never wait with a job that sleeps or polls: use `pilot leg wait --for-file <path>` and end the turn. Long builds
  and test runs go through `pilot run -- <command>`. The machine is shared, so a job may wait its turn first.

## Build and check

Always `-c Release`, as CI does. Run from the repo root.

```bash
dotnet build FC.SDK.slnx -c Release
dotnet test src/FC.SDK.Tests -c Release --no-build --filter "FullyQualifiedName~<Name>"
```

- The other test projects are `src/FC.SDK.Raw.Tests` and `src/FC.SDK.Scripting.Tests`. All are xunit.v3 with Shouldly on
  the VSTest runner. The whole suite is CI's; a leg runs the tests of its change.
- The raw fixtures (CR2, CR3) are in Git LFS, and a test without its fixture skips. A leg that touches a decoder runs
  `git lfs pull` first and reports the skip count: a skipped decode proves nothing.
- Every wait runs on the injected `TimeProvider`. `NoWallClockTests` fails on `DateTime.UtcNow`, `Stopwatch`,
  `CancelAfter`, `Thread.Sleep` and a `Task.Delay` that names no clock. A test moves a `FakeTimeProvider`.
- `BayerMosaic` is never cropped here: the crop is metadata (`ActiveArea`) the consumer applies, and the decoder's
  byte-exact check depends on it.
- AOT must stay clean: no reflection, COM through `[GeneratedComInterface]`, no `Enum.GetValues(Type)`. The IL2104 and
  IL3053 warnings from `LibUsbDotNet` are known and stay visible.
- A property that depends on the configuration goes in `src/Directory.Build.targets`, never the `.props`, where
  `$(Configuration)` is still empty.

## Compatibility and release

- **Merging to `main` publishes** the libraries to nuget.org. There is no preview package here, so a consumer waits for
  the release. The viewer's release is the maintainer's, a workflow run by hand; a flight never starts it and never
  tags.
- Consumers compile against the published package, so a binary break is a real break even when every caller still
  compiles.
- A flight that adds API bumps `VersionMajorMinor` in `src/Directory.Build.props` (additive is a minor, a break is a
  major). There is no changelog: the PR's description is the release note, so it says what changed and what a caller
  must do. Nothing derived from that number is hand-edited.
- What is measured on a body goes into `docs/` or `CLAUDE.md` with the body, the transport and the date.

## How a flight merges

- main has no merge queue. Its ruleset takes changes only through a PR with the `build` check green, requires **linear
  history** and refuses force pushes, so a PR lands by squash or rebase, never as a merge commit. Take main by a merge
  (`git fetch origin`, `git merge origin/main`), never a rebase, and never push with `--force`. A merge that resolved a
  conflict cannot be rebased onto main; say so in the leg's report, so the PR lands squashed.
- Keep a flight's commits few and each one whole.

## Writing

No em-dashes, and no `--` in their place: a full stop, a comma, a semicolon or parentheses. This holds for prose,
comments and commit messages. Keep existing comments unless they are outdated or wrong.
