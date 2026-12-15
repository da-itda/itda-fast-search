# Fast Search Itda for macOS

Find local apps, folders, documents, and Obsidian notes. Search by name, date, or indexed content in the folders you choose. For Obsidian vaults, search Markdown text and frontmatter aliases, and follow related wiki-linked notes.

[Mac setup preview](../docs/fast-search-itda-menu-settings.jpg) · [Raycast preview](../docs/fast-search-itda-raycast.jpg) · [App icon](assets/icon.png)

## Use It on Your Mac

Open **Fast Search Itda** from Applications or Spotlight. In Settings, choose your search folders, leave **Automatically refresh when files change** and **Show these folders in Spotlight** on, then select **Save & Refresh**. Use the lightning icon in the menu bar to check your folders, view indexing status, or open Settings. Enable **Open at Login** in Settings if you want the app to start each time you sign in. Files macOS adds beside your own, such as `._` files from USB drives or unzipped Mac archives and `.DS_Store`, are left out of results.

The Mac app includes the local search engine. Install it in Applications or your user Applications folder to use the same engine and index from the optional Raycast extension. [Raycast setup and launcher links](../raycast-extension/README.md)

## Find More in Spotlight

Open Spotlight and enter a document title, an Obsidian note alias, or text from a document preview. Fast Search Itda adds indexed Markdown notes, PDFs, Word documents, and plain text files from your chosen folders.

While Fast Search Itda is running, changes in watched folders refresh the local index and the affected Spotlight results. The app skips online-only content. macOS controls result layout and ranking. In **Spotlight Settings**, you can narrow the folders or select **Turn Off** to remove the entries Fast Search Itda added. Use **Refresh Now** in the menu bar for a manual update.

## Search by Meaning

AI semantic search is off unless you turn it on. To also find documents whose words differ from your search, open Settings → **AI Search** and choose one of these:

- **Built-in model (EmbeddingGemma)**: agree to the Gemma Terms of Use and download the model (about 300 MB). It runs inside the app, without Ollama, on Macs with Apple silicon. Gemma is provided under and subject to the Gemma Terms of Use found at https://ai.google.dev/gemma/terms.
- **Ollama model**: install [Ollama](https://ollama.com/download/mac), run `ollama pull embeddinggemma` (or `bge-m3`), and enter the model name.

After indexing, the app prepares each indexed document once in the background, and the menu bar shows the progress. Searches in the app and in Raycast then list up to eight documents close in meaning under **Similar in Meaning**, after the word matches. A meaning search always finds the nearest documents, even when none is related, so this list is kept short and separate. If the model is still loading or busy preparing documents, word matches appear right away, and the files close in meaning are added when the model answers. With AI semantic search off, word search works as before.

## Build Locally

Install Xcode command-line tools and the .NET 10 SDK, then run:

```sh
./src/FastSearchItda.Mac/build.sh
```

Copy the resulting **Fast Search Itda.app** from `dist/fast-search-itda-mac-<architecture>.noindex` to Applications and open it once. The local build is signed for local testing. To build the engine only, publish `src/ComfySearch.Cli` for `osx-arm64` or `osx-x64` with the .NET SDK.

## Verify the Search Engine

Run the catalog checks against the `comfy-search` executable in the built app's `Contents/MacOS` folder:

```sh
engine="$HOME/Applications/Fast Search Itda.app/Contents/MacOS/comfy-search"
python3 tests/index-levels.py "$engine"
python3 tests/catalog-result-kinds.py "$engine"
python3 tests/catalog-smoke.py "$engine"
python3 tests/catalog-spotlight.py "$engine"
python3 tests/catalog-adoption.py "$engine"
python3 tests/catalog-related.py "$engine"
python3 tests/catalog-semantic.py "$engine"
./tests/catalog-monitor-mac.sh
./tests/spotlight-mac.sh
```
