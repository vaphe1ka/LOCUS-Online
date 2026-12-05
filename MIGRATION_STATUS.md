# Migration status

Source baseline: `vaphe1ka/LOCUS@1c2add18846405f561b157a9160f7f9ec83b8445`.
Worker SDK: `vaphe1ka/LOCUS@59f1d2ca3bec9e7292a3759d62abf9a95837c8ec`.

Backend, worker protocol, OpenAPI and deployment have been ported with their
original schema and data layout. The application still needs the coordinated
product playtest described by the game acceptance document.

The original server integration suite passed in GitHub Actions run 46994609931.
`ci/product-refs.json` records the game and converter revisions used for the
separate full product check.
