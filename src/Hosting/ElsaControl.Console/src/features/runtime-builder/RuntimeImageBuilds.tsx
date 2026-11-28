import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Container, Download } from "lucide-react";
import { useEffect, useState } from "react";
import { Link, useLocation, useNavigate, useSearchParams } from "react-router-dom";
import { useWorkspaceContext } from "@/app/WorkspaceContextProvider";
import { Button, SecondaryButton, Select } from "@/components/ui";
import { ApiError, apiRequest } from "@/lib/api/httpClient";

export type ProfilePackage = { id: string; version: string; features: string[] };
type Profile = { packages: ProfilePackage[] };
type Review = { revision: string; profile: Profile; packages: string; shells: string };
type BuildState = "Queued" | "Building" | "Verifying" | "Cancelling" | "Publishing" | "Succeeded" | "Failed" | "Cancelled";
type Job = {
  id: string;
  profile?: Profile | null;
  revision: string;
  createdAt: string;
  state: BuildState;
  result?: { image: string; compose: string; platform?: string | null } | null;
  failure?: string | null;
};
type ImageBuilds = { catalog: ProfilePackage[]; jobs: Job[] };
type BuildRequest = { profile: Profile; revision: string; requestId: string };

const terminalStates = new Set<BuildState>(["Succeeded", "Cancelled", "Failed"]);
const imageBuildPath = "/admin/runtime-builder/image-builds";
const handoffStorageKey = "elsa-control:image-build-handoff";
const stateLabels: Record<BuildState, string> = {
  Queued: "Queued",
  Building: "Building image",
  Verifying: "Checking startup",
  Cancelling: "Cancelling",
  Publishing: "Publishing image",
  Succeeded: "Ready to pull",
  Failed: "Build failed",
  Cancelled: "Cancelled",
};

export function RuntimeImageBuildEntry() {
  const { hash } = useLocation();
  const navigate = useNavigate();

  useEffect(() => {
    const value = new URLSearchParams(hash.slice(1)).get("profile");
    let handoff = "unavailable";
    if (value !== null && readProfile(value) !== null) {
      try {
        const id = crypto.randomUUID();
        sessionStorage.setItem(handoffStorageKey, JSON.stringify({ id, value }));
        handoff = id;
      } catch {
        // The review page can explain the missing selection if storage is unavailable.
      }
    }
    void navigate(`${imageBuildPath}?handoff=${handoff}`, { replace: true });
  }, [hash, navigate]);

  return <p role="status">Opening your image profile…</p>;
}

export function RuntimeImageBuildsPage() {
  const workspace = useWorkspaceContext();
  const [parameters] = useSearchParams();
  const handoff = parameters.get("handoff");
  const initial = loadHandoff(handoff);
  return (
    <main className="space-y-4">
      <Link className="text-sm text-muted-foreground hover:text-foreground" to="/admin/runtime-builder">Build configurations</Link>
      {initial === null && <p role="alert">The shared profile could not be loaded. Review your selections before building.</p>}
      {workspace.isLoading ? <p role="status">Loading workspace…</p>
        : workspace.isError ? <p role="alert">Workspace access could not load.</p>
        : !workspace.selectedWorkspaceId ? <p>Select a workspace to build an image.</p>
        : <RuntimeImageBuilds key={workspace.selectedWorkspaceId + (handoff ?? "")} workspaceId={workspace.selectedWorkspaceId} initial={initial ?? []} standalone />}
    </main>
  );
}

function loadHandoff(id: string | null): ProfilePackage[] | null {
  if (id === null) return [];
  try {
    const entry = JSON.parse(sessionStorage.getItem(handoffStorageKey) ?? "null");
    return entry?.id === id && typeof entry.value === "string" ? readProfile(entry.value) : null;
  } catch {
    return null;
  }
}

function readProfile(value: string): ProfilePackage[] | null {
  if (value.length > 8000) return null;
  try {
    const parsed: unknown = JSON.parse(value);
    return Array.isArray(parsed) && parsed.length <= 24 && parsed.every(item => item &&
      typeof item.id === "string" && typeof item.version === "string" &&
      Array.isArray(item.features) && item.features.every((feature: unknown) => typeof feature === "string")) ? parsed : null;
  } catch {
    return null;
  }
}

export function RuntimeImageBuilds({ workspaceId, initial = [], standalone = false }: {
  workspaceId: string;
  initial?: ProfilePackage[];
  standalone?: boolean;
}) {
  const workspace = useWorkspaceContext().workspaces.find(item => item.id === workspaceId);
  const canBuild = workspace?.role === "Owner" || workspace?.role === "SourceAdmin";
  const [selected, setSelected] = useState(initial);
  const [packageIndex, setPackageIndex] = useState("");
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

  const review = useMutation({
    mutationFn: (profile: Profile) => apiRequest<Review>(`${path}/preview`, { method: "POST", body: JSON.stringify(profile) }),
  });

  function change(next: ProfilePackage[]) {
    setSelected(next);
    review.reset();
    setRequest(null);
    start.reset();
  }

  const start = useMutation({
    mutationFn: (value: BuildRequest) => apiRequest<Job>(path, { method: "POST", body: JSON.stringify(value) }),
    onSuccess: (job) => { setRequest(null); refresh(job); },
    onError: (error) => {
      if (error instanceof ApiError && error.status === 409) {
        setRequest(null);
        review.reset();
      }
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

  const active = builds.data.jobs.some(job => !terminalStates.has(job.state));
  const catalog = builds.data.catalog;
  const selectedPackage = packageIndex === "" ? undefined : catalog[Number(packageIndex)];
  const matches = selected.map(selection => catalog.find(item =>
    item.id.toLowerCase() === selection.id.toLowerCase() &&
    item.version.toLowerCase() === selection.version.toLowerCase()));
  const hasUnavailableSelection = selected.some((selection, index) => {
    const approved = matches[index];
    return !approved || selection.features.some(name =>
      !approved.features.some(feature => feature.toLowerCase() === name.toLowerCase()));
  });

  function build() {
    if (!canBuild || !review.data || hasUnavailableSelection || active || start.isPending) return;
    const value = request?.revision === review.data.revision
      ? request
      : { profile: review.data.profile, revision: review.data.revision, requestId: crypto.randomUUID() };
    setRequest(value);
    start.mutate(value);
  }

  return (
    <section aria-labelledby="runtime-image-builds-title" className="mt-4 space-y-4 rounded-ui border border-border bg-surface p-4">
      <div>
        <h2 className="font-semibold" id="runtime-image-builds-title">Build a Docker image</h2>
        <p className="mt-1 text-sm text-muted-foreground">
          Choose packages and features to add to the Essentials baseline. Supply environment settings when you run the image.
        </p>
      </div>
      {hasUnavailableSelection && <div className="flex flex-wrap items-center gap-2 text-sm">
        <p>Some selections are unavailable in the pilot. Remove them or start with Essentials and choose approved packages.</p>
        <SecondaryButton type="button" onClick={() => change([])}>Start with Essentials</SecondaryButton>
      </div>}
      <div className="flex flex-wrap items-end gap-3">
        <label className="grid min-w-0 max-w-full gap-1 text-sm">
          <span className="font-medium">Approved package</span>
          <Select className="min-w-0" value={packageIndex} onChange={event => setPackageIndex(event.target.value)}>
            <option value="">Choose a package</option>
            {catalog.map((item, index) => (
              <option key={`${item.id}@${item.version}`} value={index}>{item.id} {item.version}</option>
            ))}
          </Select>
        </label>
        <SecondaryButton type="button" disabled={!selectedPackage || selected.length >= 24 || selected.some(item => item.id.toLowerCase() === selectedPackage.id.toLowerCase())}
          onClick={() => { if (selectedPackage) change([...selected, { ...selectedPackage, features: [] }]); }}>
          Add package
        </SecondaryButton>
      </div>
      {selected.map((item, index) => {
        const match = matches[index];
        const features = Array.from(new Set([...(match?.features ?? []), ...item.features]));
        return <fieldset key={`${item.id}@${item.version}`} className="space-y-2 rounded-ui border border-border p-3">
          <legend className="max-w-full break-all px-1 text-sm font-medium">{item.id} {item.version}</legend>
          {!match && <p className="text-sm text-destructive">This package version is unavailable on the selected build host.</p>}
          {features.map(feature => <label key={feature} className="flex gap-2 break-all text-sm">
            <input type="checkbox" checked={item.features.includes(feature)} onChange={event => {
              const names = event.target.checked ? [...item.features, feature] : item.features.filter(name => name !== feature);
              change(selected.map((entry, row) => row === index ? { ...entry, features: names } : entry));
            }} />
            {feature}
          </label>)}
          <SecondaryButton type="button" onClick={() => change(selected.filter((_, row) => row !== index))}>
            Remove package
          </SecondaryButton>
        </fieldset>;
      })}
      <div className="flex flex-wrap gap-2">
        <SecondaryButton type="button" onClick={() => review.mutate({ packages: selected })} disabled={hasUnavailableSelection || review.isPending}>
          {review.isPending ? "Reviewing…" : "Review profile"}
        </SecondaryButton>
        {canBuild && <Button type="button" onClick={build} disabled={!review.data || hasUnavailableSelection || active || start.isPending}>
          <Container className="h-4 w-4" /> {start.isPending ? "Starting build…" : "Build image"}
        </Button>}
      </div>
      {review.data && <details className="text-sm">
        <summary className="cursor-pointer">Reviewed recipe · {review.data.revision.slice(0, 12)}</summary>
        <p className="mt-2 font-medium">packages.txt</p>
        <pre className="max-h-48 overflow-auto p-2 text-xs">{review.data.packages}</pre>
        <p className="mt-2 font-medium">shells.json</p>
        <pre className="max-h-48 overflow-auto p-2 text-xs">{review.data.shells}</pre>
      </details>}
      {review.error && <p role="alert" className="text-sm text-destructive">{review.error.message}</p>}
      {(start.error || cancel.error) && <p role="alert" className="text-sm text-destructive">{(start.error ?? cancel.error)?.message}</p>}
      {builds.data.jobs.length > 0 && (
        <ul aria-label="Image builds" className="divide-y divide-border">
          {builds.data.jobs.map(job => (
            <li key={job.id} className="space-y-2 py-3">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div className="min-w-0">
                  <p className="break-words text-sm font-medium">{job.profile?.packages.length
                    ? job.profile.packages.map(item => item.id).join(", ")
                    : job.profile ? "Essentials baseline" : "Previous image build"}</p>
                  <p className="text-sm text-muted-foreground" role="status">{stateLabels[job.state]}</p>
                </div>
                {canBuild && ["Queued", "Building", "Verifying"].includes(job.state) && (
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
      <p className="text-sm text-muted-foreground">Sign in to the container registry with your workspace’s pull credentials.</p>
      <p className="break-all rounded-ui bg-background p-2 font-mono text-xs">
        docker pull {result.platform && `--platform ${result.platform} `}{result.image}
      </p>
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
