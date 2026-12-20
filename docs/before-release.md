# Before the release

This repository builds against the kernel **from source** because the kernel release that has `Eolent.Mail` (the outgoing e-mail module, hub ADR 0027) and `IPrincipalDirectory` (identity) is not on nuget.org yet. Hub ADR 0013 decision 4 says an add-on depends on released kernel packages only, so everything below is temporary and sits in clearly marked places. No package of this repository has been published.

## What to switch at the release

1. **Release the kernel** (`eolent-dotnet`, version `V`) with the mail module, `IPrincipalDirectory`, inbound mail and `Eolent.Files.Contracts` (the files of a record for other modules). Nothing here publishes it.
2. In `Directory.Packages.props`: set `EolentKernelVersion` to `V`.
3. In `nuget.config`: delete the `kernel-dev` source.
4. Delete `build/kernel-from-source.sh` and `.github/actions/kernel-from-source/`, and the steps `uses: ./.github/actions/kernel-from-source` and the `KERNEL_REF` variable in `.github/workflows/ci.yml`.
5. Set `<Version>` in `Directory.Build.props` and the `version` of `src/Eolent.Crm/Eolent.Crm.Api/module.json` to `V` (CI checks they are equal), restore with `dotnet restore --force-evaluate`, **remove `packages.lock.json` from `.gitignore` and commit the lock files** and put `--locked-mode` back on the restores of `ci.yml`.
6. Add the `versionRange` of the dependencies in `module.json` for the kernel minor (`>=V <next minor`).
7. Move the `Unreleased` entries of `CHANGELOG.md` into the section of `V`.
8. Make the repository public and create the ruleset of the `main` branch: GitHub's plan does not offer rulesets on a private repository, so it is saved in `docs/main-protection.ruleset.json` (`gh api -X POST repos/eolent/eolent-crm-dotnet/rulesets --input docs/main-protection.ruleset.json`). Meanwhile pull requests are merged by the maintainer after a green CI. Also make the repository public (the add-on is open source, plan decision APQ1), enable the `release` environment and `PUBLISH_ENABLED` as `docs/releasing.md` says, and tag.
9. The React package `@eolent/crm` has the same switch in its repository (`docs/before-release.md` there).
10. Add `docs/catalog-entry.json` to the `modules` of the hub's `modules/catalog.json` (replace `VERSION` and `NEXT_MINOR`; the catalog test checks it), and set `HUB_REF` of the requirements job to the hub commit that has the PRD.

11. **Parties** is packed from source too (`IPartyWriter` is not in a release yet): once the Parties release that has it is on nuget.org, set `EolentPartiesVersion` in `Directory.Packages.props` to it, delete `EolentPartiesKernelVersion`, `build/parties-from-source.sh`, the `parties-ref` input and step of `.github/actions/kernel-from-source/` and `PARTIES_REF` in `ci.yml`, and set the `parties` `versionRange` of `module.json`.

Until then `KERNEL_REF` in `ci.yml` names the commit of `eolent-dotnet` the kernel is packed from.

12. **Files module:** the CRM depends on the `files` module (message bodies, PRD E5). The release notes must tell hosts to install `FilesModule` before `CrmModule`, to build the files tables, and that removed message text stays in the files store for its retention (seven days at least). Run the job `Crm.Mail.MoveBodies` until no legacy body is left before the release that drops `EmailMessage.Body`.
