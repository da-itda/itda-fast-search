# Itda Fast Search (Mac)

Find local apps, folders, documents, and Obsidian notes on your Mac by name, date, or indexed content.

| Folder | What it is |
| --- | --- |
| [mac-app](mac-app/) | **Fast Search Itda** menu bar app. It contains the local search engine (`ComfySearch.Core`, `ComfySearch.Cli`), indexing, Spotlight integration, and the build and release scripts. |
| [raycast-extension](raycast-extension/) | Optional Raycast extension. It has no engine of its own and uses the one inside the installed Mac app. |
| [docs](docs/) | Plan, implementation notes, Mac release steps, and screenshots. |

Release the Mac app first, then the Raycast extension. See [docs/RELEASE-MAC.md](docs/RELEASE-MAC.md).

The Windows edition (컴피파일검색) shares the same engine but lives in its own repository.
