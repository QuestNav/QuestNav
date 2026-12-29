# QuestNav Docs

The [questnav.gg](https://questnav.gg) site, built with [Docusaurus](https://docusaurus.io/).

## Layout

- `docs/`: the current ("Development") docs, served under `/docs/next/`
- `versioned_docs/`, `versioned_sidebars/`, `versions.json`: docs frozen at each release; the first entry in `versions.json` is served under `/docs/`. CI adds the 2027 and later releases when it builds the site
- `src/`: the landing page and React components used by the docs
- `plugins/`: build-time loaders (awards CSV, GitHub release download counts)

## Local development

```
npm ci
npm run start
```

## Checks

```
npm run build      # fails on broken links
```

The generated Protocol Buffer, Java and C# API docs are not part of this build. CI adds them under
`/static/api/` when it publishes the site, so link to them as `pathname:///static/api/...`.

## Release versions

Every docs build in CI runs `.github/scripts/version-docs.sh`, which adds a version for each release from the docs at its
git tag. The release workflow also adds the version it is releasing, so there is nothing to do by hand. The newest version
becomes the site's default.

To correct the docs of a released version, run the script, edit `versioned_docs/version-<version>/`, and commit that
folder, its file in `versioned_sidebars/` and only its own line in `versions.json`. CI keeps committed versions as they are.

## Publishing

The release workflow builds the site and publishes it to GitHub Pages
(`.github/workflows/reusable-publish-docs.yml`). Don't use `npm run deploy`.
