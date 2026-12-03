import { environment, List } from "@raycast/api";
import { homedir } from "node:os";
import { extname, relative, sep } from "node:path";
import { isOnlineOnly, type Hit } from "./search-engine";

const matchLabels: Record<string, string> = {
  Name: "File name", Title: "Title", Folder: "Folder path", Alias: "Alias or tag", Body: "Content",
  Near: "Similar spelling", Link: "Note link", Synonym: "Synonym", Semantic: "Similar meaning",
};

const palette = {
  red: { light: "#BD3F48", dark: "#F27A84" },
  blue: { light: "#2F60B2", dark: "#83ADF8" },
  green: { light: "#267348", dark: "#70CD94" },
  teal: { light: "#08776C", dark: "#62CBB9" },
  purple: { light: "#6946B8", dark: "#B39AF1" },
  pink: { light: "#A83375", dark: "#E987BD" },
  orange: { light: "#A54B25", dark: "#F4A57E" },
  amber: { light: "#91601B", dark: "#E7B764" },
  slate: { light: "#52617A", dark: "#AAB7CE" },
} as const;

type IconColor = keyof typeof palette;
type FileType = { label: string; glyph: string; color: IconColor };
const applicationType: FileType = { label: "Application", glyph: "app-window", color: "blue" };
const folderType: FileType = { label: "Folder", glyph: "folder", color: "amber" };
const fileTypes = new Map<string, FileType>();
const groups: { extensions: string[]; type: FileType }[] = [
  { extensions: [".pdf"], type: { label: "PDF document", glyph: "file-pdf", color: "red" } },
  { extensions: [".doc", ".docx", ".rtf", ".odt", ".pages"], type: { label: "Document", glyph: "file-doc", color: "blue" } },
  { extensions: [".hwp", ".hwpx"], type: { label: "HWP document", glyph: "file-text", color: "blue" } },
  { extensions: [".ppt", ".pptx", ".key", ".odp"], type: { label: "Presentation", glyph: "presentation-chart", color: "orange" } },
  { extensions: [".xls", ".xlsx", ".xlsm", ".numbers", ".ods", ".csv", ".tsv"], type: { label: "Spreadsheet", glyph: "table", color: "green" } },
  { extensions: [".md", ".markdown"], type: { label: "Markdown", glyph: "markdown-logo", color: "slate" } },
  { extensions: [".txt", ".org", ".rst"], type: { label: "Text", glyph: "file-text", color: "slate" } },
  { extensions: [".log", ".jsonl"], type: { label: "Log", glyph: "list-bullets", color: "slate" } },
  { extensions: [".jpg", ".jpeg", ".png", ".heic", ".heif", ".webp", ".avif", ".tif", ".tiff", ".gif", ".svg", ".psd"], type: { label: "Image", glyph: "image", color: "teal" } },
  { extensions: [".mp4", ".mov", ".mkv", ".webm", ".m4v", ".avi"], type: { label: "Video", glyph: "film-strip", color: "purple" } },
  { extensions: [".mp3", ".m4a", ".wav", ".flac", ".aac", ".ogg", ".aiff"], type: { label: "Audio", glyph: "music-note", color: "pink" } },
  { extensions: [".zip", ".7z", ".rar", ".tar", ".gz", ".xz", ".bz2"], type: { label: "Archive", glyph: "file-zip", color: "amber" } },
  { extensions: [".dmg", ".iso"], type: { label: "Disk image", glyph: "hard-drives", color: "slate" } },
  { extensions: [".pkg", ".msi"], type: { label: "Installer", glyph: "package", color: "amber" } },
  { extensions: [".app", ".exe"], type: applicationType },
  { extensions: [".js", ".ts", ".jsx", ".tsx", ".py", ".cs", ".swift", ".dart", ".rs", ".go", ".java", ".html", ".css", ".sh", ".ps1", ".json", ".yaml", ".yml", ".toml", ".xml"], type: { label: "Code or configuration", glyph: "file-code", color: "slate" } },
];

for (const { extensions, type } of groups)
  for (const extension of extensions)
    fileTypes.set(extension, type);

function icon(glyph: string, color: IconColor) {
  return { source: `file-types/${glyph}.svg`, tintColor: palette[color][environment.appearance] };
}

export function resultFileType(hit: Hit) {
  const extension = extname(hit.name).toLowerCase();
  const type = (hit.kind === "folder" ? folderType :
    hit.kind === "application" ? applicationType : fileTypes.get(extension)) ?? {
    label: /^\.[a-z0-9]{1,8}$/.test(extension) ? extension.slice(1).toUpperCase() : "File",
    glyph: "file",
    color: "slate" as const,
  };
  const useAppIcon = hit.kind === "application" && extension === ".app" && !isOnlineOnly(hit);
  return { label: type.label, icon: useAppIcon ? { fileIcon: hit.path } : icon(type.glyph, type.color) };
}

export function resultCloudIcon() {
  return icon("cloud-arrow-down", "blue");
}

const home = homedir();
const dateFormat = new Intl.DateTimeFormat("en-US", { dateStyle: "medium", timeStyle: "short" });

export function resultLocation(folder: string, roots: string[]) {
  const root = roots
    .filter((path) => folder === path || folder.startsWith(path.endsWith(sep) ? path : path + sep))
    .sort((a, b) => b.length - a.length)[0];

  function abbreviated(path: string) {
    return (path === home || path.startsWith(home + sep) ? "~" + path.slice(home.length) : path).normalize("NFC");
  }

  if (!root) return abbreviated(folder);
  const parts = relative(root, folder).split(sep).filter(Boolean);
  if (parts.length <= 2) return abbreviated(folder);
  return [abbreviated(root), "…", ...parts.slice(-2)].join("/").normalize("NFC");
}

function dateLabel(value?: string) {
  if (!value) return;
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? undefined : dateFormat.format(date);
}

function matchReason(hit: Hit) {
  return hit.sources.map((source) => matchLabels[source] ?? source).join(" · ");
}

export function resultTooltip(hit: Hit) {
  const modified = dateLabel(hit.modifiedUtc);
  return [
    hit.folder,
    modified && `Modified ${modified}`,
    hit.captured && `Taken ${hit.captured.replace("T", " ").slice(0, 16)}`,
    matchReason(hit),
    hit.via && `Linked from ${hit.via}`,
    hit.contentStatus,
  ].filter(Boolean).join("\n");
}

export function ResultDetail({ hit, type }: { hit: Hit; type: string }) {
  const match = matchReason(hit);
  const modified = dateLabel(hit.modifiedUtc);
  const created = dateLabel(hit.createdUtc);
  return (
    <List.Item.Detail metadata={
      <List.Item.Detail.Metadata>
        <List.Item.Detail.Metadata.Label title="Name" text={hit.name} />
        <List.Item.Detail.Metadata.Label title="Location" text={hit.folder} />
        <List.Item.Detail.Metadata.Label title="Type" text={type} />
        <List.Item.Detail.Metadata.Separator />
        {modified && <List.Item.Detail.Metadata.Label title="Modified" text={modified} />}
        {created && <List.Item.Detail.Metadata.Label title="Created" text={created} />}
        {hit.captured && <List.Item.Detail.Metadata.Label title="Date Taken" text={hit.captured.replace("T", " ").slice(0, 16)} />}
        {match && <List.Item.Detail.Metadata.Label title="Matched By" text={match} />}
        {hit.via && <List.Item.Detail.Metadata.Label title="Linked From" text={hit.via} />}
        {hit.contentStatus && <List.Item.Detail.Metadata.Label title="Content Index" text={hit.contentStatus} />}
      </List.Item.Detail.Metadata>
    } />
  );
}
