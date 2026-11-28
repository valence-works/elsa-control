import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Container, Download } from "lucide-react";
import { useState } from "react";
import { Link } from "react-router-dom";
import { useWorkspaceContext } from "@/app/WorkspaceContextProvider";
import { Button, SecondaryButton, Select } from "@/components/ui";
import { ApiError, apiRequest } from "@/lib/api/httpClient";

type Preset = { id: string; name: string; description: string; revision: string };
type BuildState = "Queued" | "Building" | "Verifying" | "Cancelling" | "Publishing" | "Succeeded" | "Failed" | "Cancelled";
type Job = {
  id: string;
  preset: string;
  revision: string;
  createdAt: string;
  state: BuildState;
  result?: { image: string; compose: string } | null;
  failure?: string | null;
};
type ImageBuilds = { presets: Preset[]; jobs: Job[] };
type BuildRequest = { preset: string; revision: string; requestId: string };

const terminalStates = new Set<BuildState>(["Succeeded", "Cancelled", "Failed"]);
const stateLabels: Record<BuildState, string> = {
  Queued: "Queued",
  Building: "Building image",
  Verifying: "Checking startup and capabilities",
  Cancelling: "Cancelling",
  Publishing: "Publishing image",
  Succeeded: "Ready to pull",
  Failed: "Build failed",
  Cancelled: "Cancelled",
};

export function RuntimeImageBuildsPage() {
  const workspace = useWorkspaceContext();
  return (
    <main className="space-y-4">
      <Link className="text-sm text-muted-foreground hover:text-foreground" to="/admin/runtime-builder">Build configurations</Link>
      {workspace.isLoading ? <p role="status">Loading workspace…</p>
        : workspace.isError ? <p role="alert">Workspace access could not load.</p>
        : !workspace.selectedWorkspaceId ? <p>Select a workspace to build an image.</p>
        : <RuntimeImageBuilds key={workspace.selectedWorkspaceId} workspaceId={workspace.selectedWorkspaceId} standalone />}
    </main>
  );
}

export function RuntimeImageBuilds({ workspaceId, standalone = false }: { workspaceId: string; standalone?: boolean }) {
  const [presetId, setPresetId] = useState("elsa-3-import");
  const [request, setRequest] = useState<BuildRequest | null>(null);
  const queryClient = useQueryClient();
  const path = `/api/workspaces/${encodeURIComponent(workspaceId)}/builder/image-builds`;
  const queryKey = ["runtime-image-builds", workspaceId];
  const builds = useQuery({
    queryKey,
    enabled: Boolean(workspaceId),
    queryFn: () => apiRequest<ImageBuilds>(path),
    retry: false,
    refetchInterval: ({ state }) => state.data?.jobs.some(job => !terminalStates.has(job.state)) ? 1500 : false,
  });

  function refresh(job: Job) {
    queryClient.setQueryData<ImageBuilds>(queryKey, current => current && ({
      ...current,
      jobs: [job, ...current.jobs.filter(item => item.id !== job.id)].slice(0, 15),
    }));
    void queryClient.invalidateQueries({ queryKey });
  }

  const start = useMutation({
    mutationFn: (value: BuildRequest) => apiRequest<Job>(path, { method: "POST", body: JSON.stringify(value) }),
    onSuccess: (job) => { setRequest(null); refresh(job); },
    onError: (error) => {
      if (error instanceof ApiError && error.status === 409) setRequest(null);
      void queryClient.invalidateQueries({ queryKey });
    },
  });
  const cancel = useMutation({
    mutationFn: (job: Job) => apiRequest<Job>(`${path}/${job.id}/cancel`, { method: "POST" }),
    onSuccess: refresh,
    onError: () => { void queryClient.invalidateQueries({ queryKey }); },
  });

  if (builds.isPending)
    return standalone ? <p role="status">Loading image builder…</p> : null;
  if (!builds.data)
    return standalone ? <p role="status">{builds.error instanceof ApiError && builds.error.status === 404
      ? "The image builder pilot is unavailable for this workspace."
      : "Image builder could not load. Check your workspace access and try again."}</p> : null;

  const preset = builds.data.presets.find(item => item.id === presetId);
  const active = builds.data.jobs.some(job => !terminalStates.has(job.state));
  function build() {
    if (!preset || active || start.isPending) return;
    const value = request?.preset === preset.id && request.revision === preset.revision
      ? request
      : { preset: preset.id, revision: preset.revision, requestId: crypto.randomUUID() };
    setRequest(value);
    start.mutate(value);
  }

  return (
    <section aria-labelledby="runtime-image-builds-title" className="mt-4 space-y-4 rounded-ui border border-border bg-surface p-4">
      <div>
        <h2 className="font-semibold" id="runtime-image-builds-title">Build a Docker image</h2>
        <p className="mt-1 text-sm text-muted-foreground">Choose a pilot preset. The image uses that preset’s packages and default feature settings.</p>
      </div>
      <div className="flex flex-wrap items-end gap-3">
        <label className="grid gap-1 text-sm">
          <span className="font-medium">Image preset</span>
          <Select value={presetId} onChange={(event) => { setPresetId(event.target.value); start.reset(); }}>
            {builds.data.presets.map(item => <option key={item.id} value={item.id}>{item.name}</option>)}
          </Select>
        </label>
        <Button type="button" onClick={build} disabled={!preset || active || start.isPending}>
          <Container className="h-4 w-4" /> {start.isPending ? "Starting build…" : "Build image"}
        </Button>
      </div>
      {preset && <p className="text-sm text-muted-foreground">{preset.description} Recipe {preset.revision.slice(0, 12)}</p>}
      {(start.error || cancel.error) && <p role="alert" className="text-sm text-destructive">{(start.error ?? cancel.error)?.message}</p>}
      {builds.data.jobs.length > 0 && (
        <ul aria-label="Image builds" className="divide-y divide-border">
          {builds.data.jobs.map(job => (
            <li key={job.id} className="space-y-2 py-3">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div>
                  <p className="text-sm font-medium">{builds.data.presets.find(item => item.id === job.preset)?.name ?? job.preset}</p>
                  <p className="text-sm text-muted-foreground" role="status">{stateLabels[job.state]}</p>
                </div>
                {["Queued", "Building", "Verifying"].includes(job.state) && (
                  <SecondaryButton type="button" onClick={() => cancel.mutate(job)} disabled={cancel.isPending}>Cancel build</SecondaryButton>
                )}
              </div>
              {job.failure && <p className="text-sm text-destructive">{job.failure}</p>}
              {job.result && <BuildOutputs id={job.id} result={job.result} />}
              <p className="break-all text-xs text-muted-foreground">Build {job.id}</p>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}

function BuildOutputs({ id, result }: { id: string; result: NonNullable<Job["result"]> }) {
  function download() {
    const url = URL.createObjectURL(new Blob([result.compose], { type: "text/yaml" }));
    const link = document.createElement("a");
    link.href = url;
    link.download = `elsa-${id.slice(0, 8)}.compose.yaml`;
    link.click();
    window.setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  return (
    <div className="space-y-2">
      <p className="break-all rounded-ui bg-background p-2 font-mono text-xs">docker pull {result.image}</p>
      <SecondaryButton type="button" onClick={download}><Download className="h-4 w-4" /> Download Compose file</SecondaryButton>
      <details className="text-sm text-muted-foreground">
        <summary className="cursor-pointer">First-run settings</summary>
        <p className="mt-1">Add a strong <code>ELSA_ADMIN_PASSWORD</code> and three independently generated base64
          32-byte keys in a local <code>.env</code> file. Name them <code>ELSA_RECOVERY_KEY</code>,{" "}
          <code>ELSA_HIERARCHY_KEY</code>, and <code>ELSA_PAYLOAD_KEY</code>. This Compose file is for local evaluation.</p>
      </details>
    </div>
  );
}
