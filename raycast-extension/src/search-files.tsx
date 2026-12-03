import { Action, ActionPanel, Icon, List, getPreferenceValues, open, openExtensionPreferences, showToast, Toast } from "@raycast/api";
import { basename } from "node:path";
import { randomUUID } from "node:crypto";
import { useEffect, useMemo, useRef, useState } from "react";
import { ScopeForm } from "./index-scope";
import { ResultDetail, resultCloudIcon, resultFileType, resultLocation, resultTooltip } from "./result-presentation";
import { isOnlineOnly, loadScope, resolveEngine, saveScope, SearchEngine, type Scope, type HitKind, type IndexStatus, type Result } from "./search-engine";

const number = new Intl.NumberFormat("en-US");
const resultGroups: { kind: HitKind; title: string }[] = [
  { kind: "application", title: "Apps" },
  { kind: "folder", title: "Folders" },
  { kind: "document", title: "Documents" },
  { kind: "other", title: "Other" },
];

function statusTitle(status?: IndexStatus) {
  switch (status?.phase) {
    case "discovering": return "Finding files";
    case "indexing": return `Indexing ${number.format(status.total - status.pending)} of ${number.format(status.total)} files`;
    case "ready": return status.cloud ? "Local files indexed"
      : status.failed || status.foldersFailed ? "Some files need attention" : "Index up to date";
    case "error": return "Indexing stopped";
    case "paused": return "Indexing paused";
    default: return "Preparing the index";
  }
}

function statusCounts(status: IndexStatus) {
  const counts = [`${number.format(status.total)} files · ${number.format(status.indexed)} with content`];
  if (status.pending) counts.push(`${number.format(status.pending)} pending`);
  if (status.cloud) counts.push(`${number.format(status.cloud)} online only`);
  if (status.empty) counts.push(`${number.format(status.empty)} empty`);
  if (status.limited) counts.push(`${number.format(status.limited)} limited`);
  if (status.excluded) counts.push(`${number.format(status.excluded)} excluded folders`);
  const problems = status.failed + status.foldersFailed;
  if (problems) counts.push(`${number.format(problems)} need attention`);
  return counts.join(" · ");
}

export default function SearchFiles({ fallbackText = "" }: { fallbackText?: string }) {
  const { engine, searchFolder, embeddingModel } = getPreferenceValues<{
    engine?: string;
    searchFolder?: string;
    embeddingModel?: string;
  }>();
  const executable = resolveEngine(engine);
  if (!executable) return (
    <List>
      <List.EmptyView icon={Icon.Warning} title="Search Engine Not Found"
        description="Install Fast Search Itda in Applications, or choose an executable in Extension Settings."
        actions={<ActionPanel><Action title="Open Extension Settings" onAction={openExtensionPreferences} /></ActionPanel>}
      />
    </List>
  );
  return <SearchView executable={executable} searchFolder={searchFolder} embeddingModel={embeddingModel} fallbackText={fallbackText} />;
}

function SearchView({ executable, searchFolder, embeddingModel, fallbackText }: {
  executable: string; searchFolder?: string; embeddingModel?: string; fallbackText: string;
}) {
  const model = embeddingModel?.trim();
  const client = useMemo(() => new SearchEngine(executable), [executable]);
  const [scope, setScope] = useState<Scope>();
  const [scopeError, setScopeError] = useState<string>();
  const [loadingScope, setLoadingScope] = useState(true);
  const [editing, setEditing] = useState(false);
  const [run, setRun] = useState(0);
  const [text, setText] = useState(fallbackText);
  const [semantic, setSemantic] = useState(false);
  const [showFileInfo, setShowFileInfo] = useState(false);
  const [status, setStatus] = useState<IndexStatus>();
  const latestStatus = useRef<IndexStatus>(undefined);
  const [statusError, setStatusError] = useState<string>();
  const [state, setState] = useState<{ key: string; result?: Result; error?: string }>();
  const query = text.trim();
  const selectedModel = semantic && model ? model : undefined;
  const key = JSON.stringify([query, selectedModel, run]);

  useEffect(() => {
    let active = true;
    loadScope().then(
      (value) => { if (active) setScope(value); },
      (error: Error) => { if (active) setScopeError(error.message); },
    ).finally(() => { if (active) setLoadingScope(false); });
    return () => { active = false; };
  }, []);

  useEffect(() => {
    if (!scope) return;
    const controller = new AbortController();
    let lastLaunch = Date.now();
    let timer: ReturnType<typeof setTimeout>;
    const reportError = (error: Error) => {
      if (!controller.signal.aborted) setStatusError(error.message);
    };
    client.start(reportError).catch(reportError);
    async function refresh() {
      try {
        const snapshot = await client.status(controller.signal);
        if (controller.signal.aborted) return;
        latestStatus.current = snapshot;
        setStatus((previous) => previous?.revision === snapshot.revision &&
          previous.current === snapshot.current && previous.error === snapshot.error &&
          previous.excluded === snapshot.excluded && previous.limited === snapshot.limited
          ? previous : snapshot);
        if (snapshot.phase === "waiting" && Date.now() - lastLaunch >= 5_000) {
          lastLaunch = Date.now();
          client.start(reportError).catch(reportError);
        }
      } catch (error) {
        reportError(error as Error);
      }
      if (!controller.signal.aborted)
        timer = setTimeout(refresh, latestStatus.current?.phase === "ready" ? 3_000 : 1_000);
    }
    void refresh();
    return () => { controller.abort(); clearTimeout(timer); };
  }, [scope, client, run]);

  useEffect(() => {
    if (!scope || !query) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout>;
    let lastRevision: string | undefined;
    async function searchLatest() {
      const snapshot = latestStatus.current;
      const revision = selectedModel && snapshot?.phase !== "ready" ? "building" : snapshot?.revision ?? "";
      if (revision !== lastRevision) {
        lastRevision = revision;
        try {
          const result = await client.search(query, selectedModel, controller.signal);
          if (!controller.signal.aborted) setState({ key, result });
        } catch (error) {
          if (!controller.signal.aborted) setState({ key, error: (error as Error).message });
        }
      }
      if (!controller.signal.aborted) timer = setTimeout(searchLatest, 1_500);
    }
    timer = setTimeout(searchLatest, 180);
    return () => { controller.abort(); clearTimeout(timer); };
  }, [client, scope, query, selectedModel, key]);

  async function applyScope(next: Scope) {
    await saveScope(next, scope);
    latestStatus.current = undefined;
    setStatus(undefined);
    setStatusError(undefined);
    setState(undefined);
    setScopeError(undefined);
    setScope(next);
    setEditing(false);
  }

  function refreshIndex() {
    setStatusError(undefined);
    setRun((value) => value + 1);
  }

  async function retry() {
    if (!scope) return;
    try {
      await applyScope({ ...scope, retry: randomUUID() });
    } catch (error) {
      await showToast({ style: Toast.Style.Failure, title: "Could not restart indexing", message: (error as Error).message });
    }
  }

  if (loadingScope) return <List key="loading-scope" navigationTitle="Search Local Files" isLoading />;
  if (editing || !scope) {
    if (scopeError && !editing) {
      return (
        <List key="scope-error" navigationTitle="Search Local Files">
          <List.EmptyView icon={Icon.Warning} title="Could not read search settings" description={scopeError}
            actions={<ActionPanel><Action title="Choose Search Folders" onAction={() => setEditing(true)} /></ActionPanel>}
          />
        </List>
      );
    }
    return <ScopeForm scope={scope} initialFolder={searchFolder} client={client} onSave={applyScope} />;
  }

  const current = query && state?.key === key ? state : undefined;
  const result = current?.result;
  const sections = !result ? [] : semantic
    ? [{ title: "AI Semantic Search", hits: result.hits }]
    : resultGroups.map(({ kind, title }) => ({
      title,
      hits: result.hits.filter((hit) => (hit.kind ?? "other") === kind),
    })).filter(({ hits }) => hits.length > 0);
  const waiting = Boolean(query && !current);
  const building = !status || ["waiting", "discovering", "indexing"].includes(status.phase);
  const problems = (status?.failed ?? 0) + (status?.foldersFailed ?? 0);
  const indexError = statusError || status?.error;
  const showIndexStatus = building || status?.phase === "paused" || Boolean(indexError);
  const title = current?.error ? "Could not search" : !query ? "Enter a search term" : waiting ? "Searching…"
    : building || problems > 0 || status?.cloud || indexError ? "No matches in the current index" : "No results";
  const editAction = <Action title="Edit Search Scope" icon={Icon.Gear} onAction={() => setEditing(true)} />;
  async function restoreFolder(path: string) {
    if (!scope) return;
    const restoredRoots = [...new Set([...(scope.options?.restoredRoots ?? []), path])];
    await applyScope({ ...scope, options: { ...scope.options, restoredRoots } });
  }
  const statusAction = <Action.Push title="View Index Status" icon={Icon.List}
    target={<StatusView client={client} onRetry={retry} onRestore={restoreFolder} />} />;
  const refreshAction = <Action title="Refresh Index" icon={Icon.ArrowClockwise} onAction={refreshIndex} />;
  const pauseAction = <Action title={scope.options?.pause ? "Resume Indexing" : "Pause Indexing"}
    onAction={() => applyScope({ ...scope, options: { ...scope.options, pause: !scope.options?.pause } })} />;
  const nativeAction = <Action.Open title="Open Search in Mac App" icon={Icon.AppWindow}
    target={`fast-search-itda://search?q=${encodeURIComponent(query)}`} />;
  const modeAction = model && query && !waiting && (
    <Action title={semantic ? "Keyword Search" : "AI Semantic Search"}
      icon={semantic ? Icon.MagnifyingGlass : Icon.Stars} onAction={() => setSemantic(!semantic)}
    />
  );

  return (
    <List
      navigationTitle="Search Local Files"
      searchBarPlaceholder="Search apps, folders, and files"
      searchText={text}
      onSearchTextChange={(value) => { if (value.trim() !== query) setSemantic(false); setText(value); }}
      filtering={false}
      isShowingDetail={showFileInfo && Boolean(result?.hits.length)}
      isLoading={waiting || (building && !indexError)}
    >
      {sections.length ? sections.map(({ title: groupTitle, hits }) => (
        <List.Section key={groupTitle} title={groupTitle}
          subtitle={hits.length === 30 ? "Showing 30" : undefined}
        >
          {hits.map((hit) => {
            const type = resultFileType(hit);
            const cloud = isOnlineOnly(hit);
            const preview = !cloud && hit.kind !== "application" && hit.kind !== "folder";
            const name = hit.kind === "application" && hit.name.toLowerCase().endsWith(".app")
              ? hit.name.slice(0, -4) : hit.name;
            return (
              <List.Item key={hit.path} title={name}
                subtitle={resultLocation(hit.folder, scope.roots)}
                icon={type.icon}
                detail={showFileInfo ? <ResultDetail hit={hit} type={type.label} /> : undefined}
                quickLook={preview ? { path: hit.path, name } : undefined}
                accessories={[
                  ...(cloud ? [{ icon: resultCloudIcon(), tooltip: "Online only" }] : []),
                  { text: type.label, tooltip: resultTooltip(hit) },
                ]}
                actions={<ActionPanel>
                  <Action title={hit.kind === "folder" ? "Open Folder" : hit.kind === "application" ? "Open App" : "Open File"}
                    icon={type.icon} onAction={async () => {
                    await open(hit.path);
                    void client.recordOpen(hit.path).catch(() => {});
                  }} />
                  <Action title={showFileInfo ? "Hide Details" : "Show Details"} icon={Icon.Info}
                    shortcut={{ modifiers: ["cmd"], key: "i" }} onAction={() => setShowFileInfo((value) => !value)} />
                  <Action.ShowInFinder title="Show in Finder" path={hit.path} />
                  {preview && <Action.ToggleQuickLook title="Quick Look" />}
                  <Action.CopyToClipboard title="Copy Path" content={hit.path} />
                  {nativeAction}
                  {modeAction}
                  <ActionPanel.Section>{statusAction}{editAction}{refreshAction}{pauseAction}</ActionPanel.Section>
                </ActionPanel>}
              />
            );
          })}
        </List.Section>
      )) : (
        <List.Section title="Search">
          <List.Item title={title} subtitle={current?.error} icon={current?.error ? Icon.Warning : Icon.MagnifyingGlass}
            actions={<ActionPanel>{statusAction}{editAction}{refreshAction}{pauseAction}{nativeAction}{modeAction}
              {current?.error && <Action title="Open Engine Settings" onAction={openExtensionPreferences} />}
            </ActionPanel>}
          />
        </List.Section>
      )}
      {showIndexStatus && <List.Section title="Index">
        <List.Item
          title={indexError ? "Could not update the index" : statusTitle(status)}
          subtitle={indexError || undefined}
          icon={indexError ? Icon.Warning : Icon.Document}
          accessories={status?.current ? [{ text: basename(status.current), tooltip: status.current }] : []}
          actions={<ActionPanel>{statusAction}{editAction}{refreshAction}{pauseAction}
            {(problems > 0 || status?.cloud || indexError) &&
              <Action title="Retry Unavailable Files" icon={Icon.ArrowClockwise} onAction={retry} />}
          </ActionPanel>}
        />
      </List.Section>}
    </List>
  );
}

function StatusView({ client, onRetry, onRestore }: {
  client: SearchEngine; onRetry: () => Promise<void>; onRestore: (path: string) => Promise<void>;
}) {
  const [status, setStatus] = useState<IndexStatus>();
  const [error, setError] = useState<string>();
  const [filter, setFilter] = useState("problem");
  const [refresh, setRefresh] = useState(0);
  const retryRevision = useRef<string>(undefined);
  useEffect(() => {
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout>;
    async function reload() {
      let finished = false;
      try {
        const snapshot = await client.status(controller.signal, true);
        if (!controller.signal.aborted) {
          setStatus(snapshot);
          setError(undefined);
          finished = (snapshot.phase === "ready" || snapshot.phase === "error" || snapshot.phase === "paused") &&
            snapshot.revision !== retryRevision.current;
        }
      } catch (failure) {
        if (!controller.signal.aborted) setError((failure as Error).message);
      }
      if (!controller.signal.aborted && !finished) timer = setTimeout(reload, 2_000);
    }
    void reload();
    return () => { controller.abort(); clearTimeout(timer); };
  }, [client, refresh]);
  const retryAction = <Action title="Retry Unavailable Files" icon={Icon.ArrowClockwise}
    onAction={async () => { retryRevision.current = status?.revision; await onRetry(); setRefresh((value) => value + 1); }}
  />;
  return (
    <List navigationTitle="Index Status" searchBarPlaceholder="Filter by name, path, or issue" isLoading={!status && !error}
      searchBarAccessory={<List.Dropdown tooltip="Filter by status" value={filter} onChange={setFilter}>
        <List.Dropdown.Item title={`Needs attention${status ? ` (${number.format(status.failed + status.foldersFailed)})` : ""}`} value="problem" />
        <List.Dropdown.Item title={`Online only${status ? ` (${number.format(status.cloud)})` : ""}`} value="cloud" />
        <List.Dropdown.Item title={`Empty documents${status ? ` (${number.format(status.empty)})` : ""}`} value="empty" />
        <List.Dropdown.Item title={`Automatically excluded folders${status ? ` (${number.format(status.excluded)})` : ""}`} value="excluded" />
        <List.Dropdown.Item title="Content limit reached" value="limited" />
      </List.Dropdown>}
    >
      <List.Item
        title={statusTitle(status)}
        subtitle={error || status?.error || (status && statusCounts(status))}
        icon={error || status?.error ? Icon.Warning : Icon.Document}
        actions={<ActionPanel>{retryAction}</ActionPanel>}
      />
      {(status?.issues ?? []).filter((issue) => issue.kind === filter ||
        (filter === "problem" && issue.kind === "cloudFolder")).map((issue) => (
        <List.Item key={issue.path} title={basename(issue.path)} subtitle={issue.reason}
          icon={issue.folder ? Icon.Folder : issue.kind === "cloud" ? Icon.Cloud : Icon.Document}
          keywords={[issue.path, issue.reason]}
          accessories={[{ text: issue.folder ? "Folder" : "File", tooltip: issue.path }]}
          actions={<ActionPanel>
            {issue.kind === "excluded" && <Action title="Include This Folder" onAction={async () => {
              retryRevision.current = status?.revision;
              await onRestore(issue.path);
              setRefresh((value) => value + 1);
            }} />}
            <Action.ShowInFinder title="Show in Finder" path={issue.path} />
            <Action.CopyToClipboard title="Copy Path" content={issue.path} />
            {retryAction}
          </ActionPanel>}
        />
      ))}
    </List>
  );
}
