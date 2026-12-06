# Changelog

## 2.8.0-unofficial

- Restore the offline Skirmish panel and map loading on Broken Arrow 1.3.0.1. Resolve saved decks against the selected scenario's database and use the game's map preview for built-in scenarios without a separate image.
- Bind individual AI decks and disabled slots to the local scenario's players. Preserve those settings and map options when the active scenario reloads.
- Register the six Harmony hooks once and resolve their signatures before applying them.
- Restore supplemental planes and helicopters through the scoped scenario spawn service. Keep asset-loading time separate from the battle clock and report dispatch failures once per battle.
- Update the installer to back up the existing mod DLL and install a local Release build or an explicitly supplied DLL. Document the game's offline launch option and rollback steps.

See the [compatibility report](docs/COMPATIBILITY.md) for API changes and offline test results.
