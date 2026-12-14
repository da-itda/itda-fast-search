import { Action, ActionPanel, Icon, List, open, showToast, Toast } from "@raycast/api";
import { basename } from "node:path";
import { randomUUID } from "node:crypto";
import { useEffect, useMemo, useRef, useState } from "react";
import { RelatedView } from "./related-files";
import { ResultDetail, resultCloudIcon, resultFileType, resultLocation, resultTooltip } from "./result-presentation";
import { isOnlineOnly, loadPreferences, loadScope, resolveEngine, saveScope, settingsLink, SearchEngine, type Scope, type HitKind, type IndexStatus, type Result } from "./search-engine";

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
  const executable = resolveEngine();
  if (!executable) return (
    <List navigationTitle="Fast Search Itda">
      <List.EmptyView icon={Icon.Download} title="Install the Fast Search Itda App"
        description="This extension searches with the Fast Search Itda Mac app. Install it in Applications, choose your folders there, then come back."
        actions={<ActionPanel><Action.OpenInBrowser title="Get Fast Search Itda" url={appDownload} /></ActionPanel>}
      />
    </List>
  );
  return <SearchView executable={executable} fallbackText={fallbackText} />;
}

const appDownload = "https://github.com/da-itda/itda-fast-search/releases";

function SearchView({ executable, fallbackText }: { executable: string; fallbackText: string }) {
  const [model, setModel] = useState<string>();
  const client = useMemo(() => new SearchEngine(executable), [executable]);
  const [scope, setScope] = useState<Scope>();
  const [scopeError, setScopeError] = useState<string>();
  const [loadingScope, setLoadingScope] = useState(true);
  const [run, setRun] = useState(0);
  const [text, setText] = useState(fallbackText);
  const [showFileInfo, setShowFileInfo] = useState(false);
  const [status, setStatus] = useState<IndexStatus>();
  const latestStatus = useRef<IndexStatus>(undefined);
  const [statusError, setStatusError] = useState<string>();
  const [state, setState] = useState<{ key: string; result?: Result; error?: string }>();
  const query = text.trim();
  // With an AI model set, every search also lists files close in meaning after the word matches.
  const selectedModel = model || undefined;
  const key = JSON.stringify([query, selectedModel, run]);

  useEffect(() => {
    let active = true;
    loadPreferences().then((value) => {
      const chosen = value.embeddingModel?.trim() || undefined;
      if (chosen) client.warm(chosen);
      if (active) setModel(chosen);
    });
    loadScope().then(
      (value) => { if (active) setScope(value); },
      (error: Error) => { if (active) setScopeError(error.message); },
    ).finally(() => { if (active) setLoadingScope(false); });
    return () => { active = false; };
  }, [client]);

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
          const result = await client.search(query, selectedModel, controller.signal, (early) => {
            if (!controller.signal.aborted) setState({ key, result: early });
          });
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

  if (loadingScope) return <List key="loading-scope" navigationTitle="Fast Search Itda" isLoading />;
  if (!scope) return (
    <List key="no-scope" navigationTitle="Fast Search Itda">
      <List.EmptyView icon={scopeError ? Icon.Warning : Icon.Folder}
        title={scopeError ? "Could not read search settings" : "Choose Folders in Fast Search Itda"}
        description={scopeError ?? "Search folders and indexing options are set in the Fast Search Itda app."}
        actions={<ActionPanel><Action.Open title="Open Fast Search Itda Settings" icon={Icon.Gear} target={settingsLink} /></ActionPanel>}
      />
    </List>
  );

  const current = query && state?.key === key ? state : undefined;
  const result = current?.result;
  const meaningOnly = (hit: Result["hits"][number]) => hit.sources.length === 1 && hit.sources[0] === "Semantic";
  const sections = !result ? [] : [
    ...resultGroups.map(({ kind, title }) => ({
      title,
      hits: result.hits.filter((hit) => !meaningOnly(hit) && (hit.kind ?? "other") === kind),
    })),
    { title: "Similar in Meaning", hits: result.hits.filter(meaningOnly) },
  ].filter(({ hits }) => hits.length > 0);
  const waiting = Boolean(query && !current);
  const building = !status || ["waiting", "discovering", "indexing"].includes(status.phase);
  const problems = (status?.failed ?? 0) + (status?.foldersFailed ?? 0);
  const indexError = statusError || status?.error;
  const showIndexStatus = building || status?.phase === "paused" || Boolean(indexError);
  const title = current?.error ? "Could not search" : !query ? "Enter a search term" : waiting ? "Searching…"
    : building || problems > 0 || status?.cloud || indexError ? "No matches in the current index" : "No results";
  const editAction = <Action.Open title="Open Fast Search Itda Settings" icon={Icon.Gear} target={settingsLink}
    shortcut={{ modifiers: ["cmd"], key: "," }} />;
  async function restoreFolder(path: string) {
    if (!scope) return;
    const restoredRoots = [...new Set([...(scope.options?.restoredRoots ?? []), path])];
    await applyScope({ ...scope, options: { ...scope.options, restoredRoots } });
  }
  const statusAction = <Action.Push title="View Index Status" icon={Icon.List}
    target={<StatusView client={client} onRetry={retry} onRestore={restoreFolder} />} />;
  const refreshAction = <Action title="Refresh Index" icon={Icon.ArrowClockwise} onAction={refreshIndex} />;
  const nativeAction = <Action.Open title="Open Search in Mac App" icon={Icon.AppWindow}
    target={`fast-search-itda://search?q=${encodeURIComponent(query)}`} />;

  return (
    <List
      navigationTitle="Fast Search Itda"
      searchBarPlaceholder="Search apps, folders, and files"
      searchText={text}
      onSearchTextChange={setText}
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
                  {hit.kind !== "application" && hit.kind !== "folder" &&
                    <Action.Push title="Show Related Files" icon={Icon.Link} shortcut={{ modifiers: ["cmd"], key: "r" }}
                      target={<RelatedView client={client} path={hit.path} name={name} roots={scope.roots} />} />}
                  <Action.ShowInFinder title="Show in Finder" path={hit.path} />
                  {preview && <Action.ToggleQuickLook title="Quick Look" />}
                  <Action.CopyToClipboard title="Copy Path" content={hit.path} />
                  {nativeAction}
                  <ActionPanel.Section>{statusAction}{editAction}{refreshAction}</ActionPanel.Section>
                </ActionPanel>}
              />
            );
          })}
        </List.Section>
      )) : (
        <List.Section title="Search">
          <List.Item title={title} subtitle={current?.error} icon={current?.error ? Icon.Warning : Icon.MagnifyingGlass}
            actions={<ActionPanel>{statusAction}{editAction}{refreshAction}{nativeAction}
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
          actions={<ActionPanel>{statusAction}{editAction}{refreshAction}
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
