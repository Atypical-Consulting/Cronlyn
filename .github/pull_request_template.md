## What and why

<!-- One change per pull request. Link the issue it resolves: "Closes #123". -->

## Checklist

- [ ] The title follows Conventional Commits (`feat(mcp): ...`, `fix(efcore): ...`); a breaking change has `!` and a `BREAKING CHANGE:` footer.
- [ ] A changed behaviour has its scenario in `tests/Cronlyn.Specs/Features`, written before the code.
- [ ] The docs page that describes it is updated (and `docs/reference.md` for codes, analyzers, defaults, telemetry names or packages; `docs/llms.txt` and `docs/index.md` for a page added, renamed or removed).
- [ ] The architecture JSON and its rendering are updated, if a package, component, storage, endpoint or v1/v2 status changed.
- [ ] A public API change is recorded in `PublicAPI.Unshipped.txt`.
- [ ] `dotnet test -- --filter-not-trait "Category=v2" --filter-not-trait "Category=infra"` is green. Full `dotnet test` (needs Docker) if storage is touched.
