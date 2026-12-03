# Fast Search Itda

Search apps, folders, documents, and Obsidian notes on your Mac. Fast Search Itda indexes the folders you choose and keeps the search index on your device.

- Find apps and folders as well as files. Results are grouped by type.
- Search file names, paths, dates, and indexed content. Try `ext:pdf last 7 days` or `in:"Client Files"`.
- Add an Obsidian vault as a search folder to find Markdown content, frontmatter aliases, and related wiki-linked notes.
- Open a result, show it in Finder, or press Space to use Quick Look on supported files. Optional semantic search uses a local Ollama model.

## Open from Spotlight

Install **Fast Search Itda.app** in Applications and open it once. Choose search folders in Settings, enable **Show these folders in Spotlight**, and select **Save & Refresh**. Then open Spotlight and search for a document title or Obsidian alias. The lightning icon in the menu bar shows index status and provides access to Settings. Raycast is optional.

## Set Up the Raycast Extension

Install **Fast Search Itda.app** in `/Applications` or `~/Applications`. The extension finds the bundled engine there. If your engine is elsewhere, set **Custom Search Engine** to its executable in Raycast Extension Settings.

For local development, run `npm ci` and `npm run dev` in this folder. In Raycast, run **Search Local Files**. Both interfaces use the same local index and search folders. Existing Comfy Search users keep their previous index and folders. The renamed command has a separate Raycast identity, so assign a Raycast hotkey or fallback to **Search Local Files** if you previously used one.

## Use Another Launcher

Use `fast-search-itda://search` in an Open URL action in Shortcuts or another launcher. To prefill a search, URL-encode the query and add it as `q`.

```sh
open 'fast-search-itda://search?q=meeting%20notes'
```

The link opens the search window. Choose a result to open it.

## Indexing

The default scope searches names and metadata for files in the selected folders. Content previews are on for PDF, Word, Markdown, and plain text. In Raycast, **Edit Search Scope** lets you adjust formats, preview limits, and indexing of full content by folder. Online-only files are indexed by name without downloading them. Use **Refresh Index** to pick up file changes.

## Build the Mac App

From the project root, run `./src/FastSearchItda.Mac/build.sh` with Xcode command-line tools and .NET 10 installed. The script builds an app bundle under `dist/fast-search-itda-mac-<architecture>.noindex` and includes the matching local engine. The build can be used for local testing. Distribution to other Macs requires signing and notarization for outside-the-App-Store release.
