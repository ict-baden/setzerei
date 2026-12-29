# Contributing

Thank you for your interest!

## Before larger changes

Please open an issue first and describe your plan in a few words. This avoids doing work twice.

## Pull requests

- One topic per pull request, with tests.
- `dotnet build Setzerei.slnx -c Release` without errors or new warnings, `dotnet test Setzerei.slnx -c Release` and `node --test tests/ui/*.test.mjs` green.
- No hard-coded texts: new texts go into all five language files (en, de, es, fr, zh-Hans).
- Every new `.cs`, `.js` and `.css` file starts with `SPDX-License-Identifier: MIT` in a comment.
- Commit messages in German; `CHANGELOG.md` (section *Unreleased*) and the documentation in English.
- No test may reach a real printer.
- No new dependencies without asking first. Permissive licences only (MIT, BSD, Apache-2.0, ISC), no GPL or AGPL.
- No passwords, internal host names or customer data in code, tests or screenshots.
- Clean room: only your own work, the public manufacturer documentation of the printer languages (programming manuals, data sheets) and open specifications. No code, texts, icons or images from other label software. Every statement about a printer language names its source in a comment.

## Developer Certificate of Origin (DCO)

With every commit you certify that you may contribute your work under the licence of this project (MIT), see [developercertificate.org](https://developercertificate.org/). Sign off every commit with `-s`:

```
git commit -s -m "Fehler beim Lesen leerer Dateien behoben"
```

This adds `Signed-off-by: Name <email>`.

More on structure, tests and languages: [docs/development.md](docs/development.md).
