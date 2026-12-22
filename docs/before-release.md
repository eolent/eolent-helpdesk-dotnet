# Before the release

This repository is private and unreleased. It builds on the **released** kernel packages from nuget.org (`EolentKernelVersion` in `Directory.Packages.props`), so the kernel needs no switch. What is left at the release:

1. **Version.** One version for all of Eolent (hub ADR 0013, amended): set `<Version>` in `Directory.Build.props` and the `version` of `src/Eolent.Helpdesk/Eolent.Helpdesk.Api/module.json` to the kernel's version of the release (CI checks they are equal), and `EolentKernelVersion` to the same. Add the `versionRange` of the dependencies in `module.json` for the kernel minor (`>=V <next minor`).
2. **CRM and Parties Contracts.** From the step that needs them, the CRM and Parties Contracts are packed from source (the CRM release is not on nuget.org yet). At the release, replace them with the released packages and delete the scripts and CI steps that pack them.
3. Move the `Unreleased` entries of `CHANGELOG.md` into the section of `V`.
4. Make the repository public and create the ruleset of the `main` branch: GitHub's plan does not offer rulesets on a private repository, so it is saved in `docs/main-protection.ruleset.json` (`gh api -X POST repos/eolent/eolent-helpdesk-dotnet/rulesets --input docs/main-protection.ruleset.json`).
5. The React package `@eolent/helpdesk` has the same switch in its repository.
6. Add `docs/catalog-entry.json` to the `modules` of the hub's `modules/catalog.json` (replace `VERSION` and `NEXT_MINOR`; the catalog test checks it), and set `HUB_REF` of the requirements job to the hub commit that has the PRD.
7. The release notes tell hosts to install the `files` module before `HelpdeskModule` once messages (PRD M2) are built, and to build the files tables.
