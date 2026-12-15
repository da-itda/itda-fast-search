import { execFile, spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import { accessSync, closeSync, constants, existsSync, openSync } from "node:fs";
import { mkdir, readFile, rename, rm, writeFile } from "node:fs/promises";
import { join } from "node:path";
import { homedir } from "node:os";
import { promisify } from "node:util";

export type HitKind = "application" | "folder" | "document" | "other";

export type Hit = {
  path: string;
  name: string;
  folder: string;
  modifiedUtc: string;
  size: number;
  kind?: HitKind;
  sources: string[];
  via?: string;
  captured?: string;
  createdUtc?: string;
  contentStatus?: string;
};

export type Result = { total: number; hits: Hit[]; documentsCompared?: number };
export type CatalogOptions = {
  skipGenerated?: boolean;
  restoredRoots?: string[];
  full?: { folder: string; extensions: string[] }[];
  previewBytes?: number;
  pdfPages?: number;
  csvMaxBytes?: number;
  photoDates?: boolean;
  pause?: boolean;
};
export type Scope = { roots: string[]; extensions: string[]; excludeRoots?: string[]; retry?: string; options?: CatalogOptions };
export type Issue = {
  path: string; reason: string; folder: boolean;
  kind: "problem" | "cloud" | "empty" | "excluded" | "limited" | "cloudFolder";
};
export type Estimate = { files: number; excluded: Issue[]; issues: Issue[] };

export type RelatedFile = {
  path: string; name: string; folder: string; kind: HitKind; modifiedUtc: string;
  reasons: string[]; openedTogether: number;
};

export type IndexStatus = {
  phase: "waiting" | "discovering" | "indexing" | "ready" | "error" | "paused";
  total: number;
  indexed: number;
  pending: number;
  failed: number;
  foldersFailed: number;
  cloud: number;
  empty: number;
  metadataOnly: number;
  excluded: number;
  limited: number;
  revision: string;
  error?: string;
  issues?: Issue[];
  current?: string;
};

const run = promisify(execFile);
const support = join(homedir(), "Library", "Application Support");
const current = join(support, "Fast Search Itda", "document-catalog");
const legacy = join(support, "com.raycast.macos", "extensions", "comfy-search", "document-catalog");
/** The model name of the AI model that runs inside the engine; the Mac app downloads it into `models`. */
export const builtInModel = "builtin:embeddinggemma-300m";
const engineEnvironment = {
  ...process.env, FAST_SEARCH_ITDA_LANGUAGE: "en-US",
  COMFY_SEARCH_MODEL_DIR: join(support, "Fast Search Itda", "models", "embeddinggemma-300m-q8"),
};

function paths() {
  const directory = !existsSync(join(current, "scope.json")) && existsSync(join(legacy, "scope.json")) ? legacy : current;
  return { directory, configuration: join(directory, "scope.json"), database: join(directory, "file-levels.sqlite"),
    log: join(directory, "index.log") };
}

export function resolveEngine() {
  const paths = [join(homedir(), "Applications"), "/Applications"]
    .map((folder) => join(folder, "Fast Search Itda.app", "Contents", "MacOS", "comfy-search"));
  return paths.find((path) => {
    try { accessSync(path, constants.X_OK); return true; } catch { return false; }
  });
}

export function isOnlineOnly(hit: Hit) {
  return hit.contentStatus === "Online only" || hit.contentStatus === "다운로드 대기";
}

export async function loadScope(configuration = paths().configuration): Promise<Scope | undefined> {
  try {
    return JSON.parse(await readFile(configuration, "utf8")) as Scope;
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error;
  }
}

/** Settings the Mac app keeps for the extension, such as the AI semantic search model. */
export async function loadPreferences(): Promise<{ embeddingModel?: string }> {
  try {
    return JSON.parse(await readFile(join(paths().directory, "preferences.json"), "utf8"));
  } catch {
    return {};
  }
}

export const settingsLink = "fast-search-itda://settings";

export async function saveScope(scope: Scope, expected?: Scope) {
  const { directory, configuration } = paths();
  if (JSON.stringify(await loadScope(configuration)) !== JSON.stringify(expected)) {
    throw new Error("Search settings changed in the Mac app. Reopen Fast Search Itda before saving.");
  }
  await mkdir(directory, { recursive: true, mode: 0o700 });
  const temporary = join(directory, randomUUID() + ".json");
  try {
    await writeFile(temporary, JSON.stringify(scope), { mode: 0o600 });
    await rename(temporary, configuration);
  } finally {
    await rm(temporary, { force: true });
  }
}

export class SearchEngine {
  constructor(private readonly executable: string) {}

  async start(onFailure: (error: Error) => void) {
    const { directory, configuration, database, log } = paths();
    await mkdir(directory, { recursive: true, mode: 0o700 });
    // With an AI model set, the same process prepares meaning vectors after the content.
    const model = (await loadPreferences()).embeddingModel?.trim();
    const args = ["-n", "8", this.executable, "catalog-index", database, configuration, ...(model ? ["--model", model] : [])];
    const output = openSync(log, "a", 0o600);
    let child;
    try {
      child = spawn("/usr/bin/nice", args, {
        detached: true,
        stdio: ["ignore", "ignore", output],
        env: engineEnvironment,
      });
    } finally {
      closeSync(output);
    }
    child.on("error", onFailure);
    child.on("exit", (code, signal) => {
      if (signal) onFailure(new Error("Indexing was interrupted. Retry to continue."));
      if (code && code !== 130) {
        void readFile(log, "utf8").then(
          (text) => onFailure(new Error(text.trim().split("\n").at(-1) || `The search engine exited (${code}).`)),
          () => onFailure(new Error(`The search engine exited (${code}).`)),
        );
      }
    });
    child.unref();
  }

  status(signal?: AbortSignal, details = false) {
    return this.request<IndexStatus>("catalog-status", details ? ["--details"] : [], signal);
  }

  /**
   * With an AI model, word matches may arrive first (the model is loading or busy preparing documents);
   * `early` shows them, and the returned promise gives the full list with files close in meaning.
   */
  search(query: string, model?: string, signal?: AbortSignal, early?: (result: Result) => void) {
    if (!model) return this.request<Result>("catalog-search", [query], signal);
    const { database, configuration } = paths();
    return new Promise<Result>((resolve, reject) => {
      const child = spawn(this.executable, ["catalog-search", database, configuration, query, model, "--stream"],
        { env: engineEnvironment, signal, stdio: ["ignore", "pipe", "pipe"] });
      let pending = "";
      let errors = "";
      let last: Result | undefined;
      const take = (line: string) => {
        if (!line.trim()) return;
        last = JSON.parse(line) as Result;
        early?.(last);
      };
      child.stdout.setEncoding("utf8").on("data", (chunk: string) => {
        pending += chunk;
        for (let end = pending.indexOf("\n"); end >= 0; end = pending.indexOf("\n")) {
          take(pending.slice(0, end));
          pending = pending.slice(end + 1);
        }
      });
      child.stderr.setEncoding("utf8").on("data", (chunk: string) => { errors += chunk; });
      child.on("error", reject);
      child.on("close", (code) => {
        try {
          take(pending);
          if (code === 0 && last) resolve(last);
          else reject(new Error(errors.trim() || "The search engine could not finish the request."));
        } catch (error) {
          reject(error as Error);
        }
      });
    });
  }

  /** Loads the AI model in Ollama while the user types, so the first query still gets meaning results. */
  warm(model: string) {
    // The built-in model lives in the engine process, which ends after the warm-up, so there is nothing to keep.
    if (model === builtInModel) return;
    run(this.executable, ["meaning-warm", model], { env: engineEnvironment }).catch(() => undefined);
  }

  related(path: string, signal?: AbortSignal) {
    return this.request<RelatedFile[]>("catalog-related", [path], signal);
  }

  async estimate(scope: Scope, signal?: AbortSignal) {
    const { directory } = paths();
    await mkdir(directory, { recursive: true, mode: 0o700 });
    const temporary = join(directory, randomUUID() + ".json");
    try {
      await writeFile(temporary, JSON.stringify(scope), { mode: 0o600 });
      return await this.request<Estimate>("catalog-estimate", [], signal, temporary);
    } finally {
      await rm(temporary, { force: true });
    }
  }

  async recordOpen(path: string) {
    await run(this.executable, ["catalog-open", paths().database, path]);
  }

  private async request<T>(command: string, args: string[], signal?: AbortSignal, config?: string): Promise<T> {
    try {
      const { database, configuration } = paths();
      const { stdout } = await run(this.executable, [command, database, config ?? configuration, ...args], {
        encoding: "utf8",
        maxBuffer: 64 * 1024 * 1024,
        env: engineEnvironment,
        signal,
      });
      return JSON.parse(stdout) as T;
    } catch (error) {
      const failure = error as Error & { stderr?: string };
      throw new Error(failure.stderr?.trim() || failure.message, { cause: error });
    }
  }
}
