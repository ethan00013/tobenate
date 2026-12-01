## Summary

<!-- What this changes and why. Link the issue: "Fixes #123". -->

## Changes

<!-- The main changes, as file:line references where helpful. -->

-

## Testing

<!-- How you verified it. Be specific about what ran and what you observed. -->

- [ ] `dotnet build bot/tobenate.csproj` passes with zero warnings
- [ ] `dotnet test bot/tests/tobenate.tests.csproj` passes
- [ ] Tested against a 26.3 server (describe below), or not applicable
- [ ] Ran or added a scenario in `bot/tools/scenarios/`, or not applicable

<!-- Server version, difficulty, command given, what happened. -->

## Checklist

- [ ] One concern only, with no unrelated refactors or formatting
- [ ] Game mechanics checked against the decompiled 26.3 source, referenced in a comment or below
- [ ] No traffic or movement a vanilla client could not produce
- [ ] Docs updated (`bot/docs/`, README commands table) if behaviour or commands changed
- [ ] No secrets, server files, world data, logs, `bot/state/` or Mojang assets
- [ ] AI-assisted changes are marked with a `Co-Authored-By:` trailer

By submitting this pull request I agree to the contribution terms in [CONTRIBUTING.md](https://github.com/ethan00013/tobenate/blob/master/CONTRIBUTING.md#license-and-contributions).
