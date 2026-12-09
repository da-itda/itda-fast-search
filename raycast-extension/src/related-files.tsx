import { Action, ActionPanel, Color, Icon, List, open } from "@raycast/api";
import { useEffect, useState } from "react";
import { resultFileType, resultLocation } from "./result-presentation";
import { type Hit, type RelatedFile, type SearchEngine } from "./search-engine";

const reasons: Record<string, { text: string; color: Color }> = {
  sameName: { text: "Same name", color: Color.Green },
  linksTo: { text: "Linked in this note", color: Color.Purple },
  linkedFrom: { text: "Links here", color: Color.Purple },
  version: { text: "Other version", color: Color.Blue },
  openedTogether: { text: "Opened together", color: Color.Orange },
  sameDay: { text: "Same folder, same day", color: Color.SecondaryText },
  createdTogether: { text: "Created together", color: Color.SecondaryText },
};

export function reasonText(reason: string, opened: number) {
  const label = reasons[reason]?.text ?? reason;
  return reason === "openedTogether" && opened > 1 ? `${label} ×${opened}` : label;
}

/** Files connected to one result by name, folder, time, what was opened with it, and note links. */
export function RelatedView({ client, path, name, roots }: {
  client: SearchEngine; path: string; name: string; roots: string[];
}) {
  const [items, setItems] = useState<RelatedFile[]>();
  const [error, setError] = useState<string>();

  useEffect(() => {
    const controller = new AbortController();
    client.related(path, controller.signal).then(setItems, (failure: Error) => {
      if (!controller.signal.aborted) setError(failure.message);
    });
    return () => controller.abort();
  }, [client, path]);

  return (
    <List navigationTitle={`Related to ${name}`} isLoading={!items && !error}>
      {items?.length === 0 || error ? (
        <List.EmptyView icon={error ? Icon.Warning : Icon.Link}
          title={error ? "Could not find related files" : "No related files"}
          description={error ?? "No other versions, files from the same folder and day, files opened together, or note links were found."} />
      ) : items?.map((item) => {
        const hit: Hit = { path: item.path, name: item.name, folder: item.folder, modifiedUtc: item.modifiedUtc,
          size: 0, kind: item.kind, sources: [] };
        const type = resultFileType(hit);
        return (
          <List.Item key={item.path} title={item.name} subtitle={resultLocation(item.folder, roots)} icon={type.icon}
            quickLook={{ path: item.path, name: item.name }}
            accessories={item.reasons.map((reason) => ({
              tag: { value: reasonText(reason, item.openedTogether), color: reasons[reason]?.color },
            }))}
            actions={<ActionPanel>
              <Action title="Open File" icon={type.icon} onAction={async () => {
                await open(item.path);
                void client.recordOpen(item.path).catch(() => {});
              }} />
              <Action.Push title="Show Related Files" icon={Icon.Link} shortcut={{ modifiers: ["cmd"], key: "r" }}
                target={<RelatedView client={client} path={item.path} name={item.name} roots={roots} />} />
              <Action.ShowInFinder title="Show in Finder" path={item.path} />
              <Action.ToggleQuickLook title="Quick Look" />
              <Action.CopyToClipboard title="Copy Path" content={item.path} />
            </ActionPanel>}
          />
        );
      })}
    </List>
  );
}
