/// <reference types="@raycast/api">

/* 🚧 🚧 🚧
 * This file is auto-generated from the extension's manifest.
 * Do not modify manually. Instead, update the `package.json` file.
 * 🚧 🚧 🚧 */

/* eslint-disable @typescript-eslint/ban-types */

type ExtensionPreferences = {
  /** Initial Search Folder - Choose a starting folder for the search index. */
  "searchFolder"?: string,
  /** Custom Search Engine - Leave blank to use the engine included in Fast Search Itda for Mac. */
  "engine"?: string,
  /** Ollama Embedding Model - Optionally enter a local model name for semantic search. */
  "embeddingModel"?: string
}

/** Preferences accessible in all the extension's commands */
declare type Preferences = ExtensionPreferences

declare namespace Preferences {
  /** Preferences accessible in the `search-files` command */
  export type SearchFiles = ExtensionPreferences & {}
}

declare namespace Arguments {
  /** Arguments passed to the `search-files` command */
  export type SearchFiles = {}
}

