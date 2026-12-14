# Fast Search Itda

Search apps, folders, documents, and Obsidian notes on your Mac. Fast Search Itda indexes the folders you choose and keeps the search index on your device.

- Find apps and folders as well as files. Results are grouped by type.
- Search file names, paths, dates, and indexed content. Try `ext:pdf last 7 days` or `in:"Client Files"`.
- Add an Obsidian vault as a search folder to find Markdown content, frontmatter aliases, and related wiki-linked notes.
- Show Related Files (⌘R) lists other versions, files from the same folder and day, files you opened together, and linked notes, each with the reason.
- Open a result, show it in Finder, or press Space to use Quick Look on supported files. With an AI model chosen in the app, up to eight documents close in meaning follow the word matches under **Similar in Meaning**.

## Open from Spotlight

Install **Fast Search Itda.app** in Applications and open it once. Choose search folders in Settings, enable **Show these folders in Spotlight**, and select **Save & Refresh**. Then open Spotlight and search for a document title or Obsidian alias. The lightning icon in the menu bar shows index status and provides access to Settings. Raycast is optional.

## Set Up the Raycast Extension

The extension is a search window for the **Fast Search Itda** Mac app. Install the app in `/Applications` or `~/Applications` and choose your folders in its Settings. The extension needs no settings of its own: it uses the app's engine, index, and search folders.

In Raycast, run **Fast Search Itda**. To change folders, file types, exclusions, or other options, choose **Open Fast Search Itda Settings** (⌘,) in the Action Panel.

For local development, run `npm ci` and `npm run dev` in this folder.

## Use Another Launcher

Use `fast-search-itda://search` in an Open URL action in Shortcuts or another launcher. To prefill a search, URL-encode the query and add it as `q`.

```sh
open 'fast-search-itda://search?q=meeting%20notes'
```

The link opens the search window. Choose a result to open it.

## Indexing

The default scope searches names and metadata for files in the selected folders. Content previews are on for PDF, Word, Markdown, and plain text. Adjust file types, excluded folders, reading limits, and full content by folder in the app's Settings. Online-only files are indexed by name without downloading them. Use **Refresh Index** to pick up file changes.

## Build the Mac App

From the `mac-app` folder, run `./src/FastSearchItda.Mac/build.sh` with Xcode command-line tools and .NET 10 installed. The script builds an app bundle under `dist/fast-search-itda-mac-<architecture>.noindex` and includes the matching local engine. The build can be used for local testing. Distribution to other Macs requires signing and notarization for outside-the-App-Store release.
