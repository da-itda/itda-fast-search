import { Action, ActionPanel, Form } from "@raycast/api";
import { useEffect, useRef, useState } from "react";
import { resolve, sep } from "node:path";
import { type Estimate, type Scope, type SearchEngine } from "./search-engine";

const documents = [[".pdf", "PDF"], [".docx", "Word"], [".csv", "CSV"], [".tsv", "TSV"]];
const notes = [[".md", "Markdown"], [".markdown", "Markdown"], [".txt", "Text"]];
const previewTypes = [...documents, ...notes];
const fullTypes = [...previewTypes, [".log", "Log"], [".jsonl", "JSONL"], [".json", "JSON"],
  [".yaml", "YAML"], [".yml", "YAML"], [".org", "Org"], [".rst", "reStructuredText"]];
const defaultTypes = [".pdf", ".docx", ".md", ".markdown", ".txt"];
const inside = (root: string, candidate: string) =>
  resolve(root) === resolve(candidate) || resolve(candidate).startsWith(resolve(root) === sep ? sep : resolve(root) + sep);
const number = new Intl.NumberFormat("en-US");

export function ScopeForm({
  scope, initialFolder, client, onSave,
}: { scope?: Scope; initialFolder?: string; client: SearchEngine; onSave: (scope: Scope) => Promise<void> }) {
  const [roots, setRoots] = useState(scope?.roots ?? (initialFolder ? [initialFolder] : []));
  const [extensions, setExtensions] = useState(scope?.extensions ?? defaultTypes);
  const [exclusions, setExclusions] = useState(scope?.excludeRoots ?? []);
  const [showExclusions, setShowExclusions] = useState(exclusions.length > 0);
  const [showExtensions, setShowExtensions] = useState(false);
  const [skipGenerated, setSkipGenerated] = useState(scope?.options?.skipGenerated ?? true);
  const [photoDates, setPhotoDates] = useState(scope?.options?.photoDates ?? false);
  const [showAdvanced, setShowAdvanced] = useState(false);
  const [previewKiB, setPreviewKiB] = useState(String((scope?.options?.previewBytes ?? 65536) / 1024));
  const [pdfPages, setPdfPages] = useState(String(scope?.options?.pdfPages ?? 5));
  const [csvMiB, setCsvMiB] = useState(String((scope?.options?.csvMaxBytes ?? 10 * 1048576) / 1048576));
  const [showFull, setShowFull] = useState((scope?.options?.full?.length ?? 0) > 0);
  const [full, setFull] = useState(scope?.options?.full ?? []);
  const [fullFolders, setFullFolders] = useState(full.map((rule) => rule.folder));
  const [fullFolder, setFullFolder] = useState(fullFolders[0] ?? "");
  const [preview, setPreview] = useState<{ key: string; result: Estimate }>();
  const [error, setError] = useState<string>();
  const [saving, setSaving] = useState(false);
  const request = useRef<AbortController>(undefined);
  useEffect(() => () => request.current?.abort(), []);

  const excludeRoots = showExclusions ? exclusions : [];
  const next: Scope = {
    roots, extensions, excludeRoots,
    options: {
      ...scope?.options, skipGenerated, photoDates, previewBytes: Number(previewKiB) * 1024,
      pdfPages: Number(pdfPages), csvMaxBytes: Number(csvMiB) * 1048576,
      full: showFull ? full.filter((rule) => fullFolders.includes(rule.folder) && rule.extensions.length > 0) : [],
    },
  };
  const key = JSON.stringify(next);
  const currentEstimate = preview?.key === key ? preview.result : undefined;

  function toggle(values: string[], checked: boolean) {
    setExtensions((current) => checked ? [...new Set([...current, ...values])] : current.filter((ext) => !values.includes(ext)));
  }

  async function submit() {
    if (saving) return;
    if (!roots.length) return setError("Choose at least one search folder.");
    if (excludeRoots.some((folder) => roots.includes(folder) || !roots.some((root) => inside(root, folder))))
      return setError("Choose exclusions within the search folders.");
    if (next.options?.full?.some((rule) => !roots.some((root) => inside(root, rule.folder)) ||
        excludeRoots.some((excluded) => inside(excluded, rule.folder))))
      return setError("Choose full-content folders within the search folders and outside exclusions.");
    const bytes = Number(previewKiB), pages = Number(pdfPages), csv = Number(csvMiB);
    if (!Number.isInteger(bytes) || bytes < 1 || bytes > 64 || !Number.isInteger(pages) || pages < 1 || pages > 5 ||
        !Number.isInteger(csv) || csv < 1)
      return setError("Enter whole numbers: 1–64 KiB for text, 1–5 PDF pages, and at least 1 MiB for CSV.");
    setError(undefined);
    setSaving(true);
    try {
      if (currentEstimate) {
        await onSave(next);
      } else {
        const controller = new AbortController();
        request.current = controller;
        const result = await client.estimate(next, controller.signal);
        setPreview({ key, result });
      }
    } catch (failure) {
      if (!request.current?.signal.aborted) setError((failure as Error).message);
    } finally {
      setSaving(false);
    }
  }

  function fullToggle(extension: string, checked: boolean) {
    const current = full.find((rule) => rule.folder === fullFolder)?.extensions ?? [];
    setFull([...full.filter((rule) => rule.folder !== fullFolder), {
      folder: fullFolder,
      extensions: checked ? [...new Set([...current, extension])] : current.filter((item) => item !== extension),
    }]);
  }

  return (
    <Form navigationTitle="Search Scope" isLoading={saving}
      actions={<ActionPanel><Action.SubmitForm title={currentEstimate ? "Start Indexing" : "Preview Index Scope"} onSubmit={submit} /></ActionPanel>}
    >
      <Form.Description title="Search by Name" text="Search all files in the selected folders by name, path, and date." />
      <Form.Checkbox id="documents" label="Documents: Index PDF and Word titles and previews"
        value={[".pdf", ".docx"].some((ext) => extensions.includes(ext))}
        onChange={(checked) => toggle([".pdf", ".docx"], checked)} />
      <Form.Description text="HWP, PowerPoint, and Excel are searchable by name." />
      <Form.Checkbox id="notes" label="Text: Index Markdown and plain text previews"
        value={notes.some(([ext]) => extensions.includes(ext))}
        onChange={(checked) => toggle(notes.map(([ext]) => ext), checked)} />
      <Form.Checkbox id="photos" label="Media: Index date taken for photos" value={photoDates} onChange={setPhotoDates} />
      <Form.Description title="Log Files" text="LOG and JSONL are searchable by name. Enable full content to search inside them." />
      <Form.Checkbox id="showExtensions" label="Choose title and preview formats" value={showExtensions} onChange={setShowExtensions} />
      {showExtensions && previewTypes.map(([extension, label]) =>
        <Form.Checkbox key={extension} id={extension} label={`${label} (${extension})`}
          value={extensions.includes(extension)} onChange={(checked) => toggle([extension], checked)} />)}
      <Form.Separator />
      <Form.FilePicker id="roots" title="Search Folders" canChooseDirectories canChooseFiles={false} allowMultipleSelection
        value={roots} onChange={setRoots} />
      <Form.Checkbox id="generated" label="Skip development and installation folders (recommended)" value={skipGenerated} onChange={setSkipGenerated}
        info="Includes node_modules, .venv, .git, and generated build folders. See Index Status for exclusions." />
      <Form.Checkbox id="showExclusions" label="Exclude specific subfolders" value={showExclusions} onChange={setShowExclusions} />
      {showExclusions && <Form.FilePicker id="excludeRoots" title="Excluded Subfolders"
        canChooseDirectories canChooseFiles={false} allowMultipleSelection value={exclusions} onChange={setExclusions} />}
      <Form.Description text="Online-only files are indexed by name without downloading them." />
      <Form.Checkbox id="showFull" label="Enable full content by folder" value={showFull} onChange={setShowFull} />
      {showFull && <>
        <Form.FilePicker id="fullFolders" title="Full-Content Folders" canChooseDirectories canChooseFiles={false}
          allowMultipleSelection value={fullFolders}
          onChange={(folders) => { setFullFolders(folders); if (!folders.includes(fullFolder)) setFullFolder(folders[0] ?? ""); }} />
        {fullFolders.length > 0 && <Form.Dropdown id="fullFolder" title="Folder to Configure" value={fullFolder} onChange={setFullFolder}>
          {fullFolders.map((folder) => <Form.Dropdown.Item key={folder} value={folder} title={folder} />)}
        </Form.Dropdown>}
        {fullFolder && fullTypes.map(([extension, label]) =>
          <Form.Checkbox key={extension} id={`full${extension}`} label={`Full ${label} (${extension}) content`}
            value={full.some((rule) => rule.folder === fullFolder && rule.extensions.includes(extension))}
            onChange={(checked) => fullToggle(extension, checked)} />)}
      </>}
      <Form.Checkbox id="advanced" label="Adjust preview limits" value={showAdvanced} onChange={setShowAdvanced} />
      {showAdvanced && <>
        <Form.TextField id="previewKiB" title="Text Preview (KiB)" value={previewKiB} onChange={setPreviewKiB} />
        <Form.TextField id="pdfPages" title="PDF Preview Pages" value={pdfPages} onChange={setPdfPages} />
        <Form.TextField id="csvMiB" title="CSV/TSV Preview File Limit (MiB)" value={csvMiB} onChange={setCsvMiB} />
      </>}
      {currentEstimate && <Form.Description title="Estimated Index Scope"
        text={`${number.format(currentEstimate.files)} files · ${number.format(currentEstimate.excluded.length)} excluded folders` +
          (currentEstimate.issues.length ? ` · ${number.format(currentEstimate.issues.length)} folders need attention` : "")} />}
      {error && <Form.Description title="Review Search Settings" text={error} />}
    </Form>
  );
}
