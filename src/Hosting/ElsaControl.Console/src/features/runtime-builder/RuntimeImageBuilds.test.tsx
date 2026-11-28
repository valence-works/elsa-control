import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, Route, Routes, useLocation } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { RuntimeImageBuildEntry, RuntimeImageBuildsPage } from "./RuntimeImageBuilds";
import { apiRequest } from "@/lib/api/httpClient";

const workspace = vi.hoisted(() => ({ id: "workspace", role: "Owner" }));

vi.mock("@/app/WorkspaceContextProvider", () => ({
  useWorkspaceContext: () => ({ selectedWorkspaceId: workspace.id, workspaces: [workspace] })
}));

vi.mock("@/lib/api/httpClient", () => ({
  apiRequest: vi.fn().mockResolvedValue({ catalog: [], jobs: [] })
}));

afterEach(() => {
  sessionStorage.clear();
  workspace.role = "Owner";
  vi.mocked(apiRequest).mockResolvedValue({ catalog: [], jobs: [] });
});

function Destination() {
  const location = useLocation();
  return <>
    <output aria-label="Destination">{location.pathname + location.search + location.hash}</output>
    <RuntimeImageBuildsPage />
  </>;
}

function openProfile(path: string) {
  const client = new QueryClient();
  render(
    <MemoryRouter initialEntries={[path]}>
      <QueryClientProvider client={client}>
        <Routes>
          <Route path="/admin/runtime-builder/image-builds/open" element={<RuntimeImageBuildEntry />} />
          <Route path="/admin/runtime-builder/image-builds" element={<Destination />} />
        </Routes>
      </QueryClientProvider>
    </MemoryRouter>
  );
  return client;
}

it("opens a long profile using a short return address for sign-in", async () => {
  const features = Array.from({ length: 40 }, (_, index) => `Feature${index}${"X".repeat(124)}`);
  const profile = JSON.stringify([{ id: "Elsa.Example", version: "1.0.0", features }]);
  const fragment = new URLSearchParams({ profile }).toString();
  expect(fragment.length).toBeGreaterThan(5_000);

  openProfile(`/admin/runtime-builder/image-builds/open#${fragment}`);

  expect(await screen.findByRole("checkbox", { name: features[39] })).toBeChecked();
  expect(screen.getByLabelText("Destination")).toHaveTextContent(
    /^\/admin\/runtime-builder\/image-builds\?handoff=[a-f0-9-]{36}$/
  );
});

it("explains when the shared profile could not be loaded", async () => {
  openProfile("/admin/runtime-builder/image-builds/open#profile=invalid");
  expect(await screen.findByRole("alert")).toHaveTextContent("The shared profile could not be loaded.");
});

it("lets the user replace an unavailable package and build the reviewed profile", async () => {
  const approved = { id: "Elsa.Http", version: "4.0.0", features: ["Http"] };
  const approvedProfile = { packages: [approved] };
  vi.mocked(apiRequest).mockImplementation(async (_path, options) => {
    if (options?.method !== "POST") return { catalog: [approved], jobs: [] };
    if (_path.endsWith("/preview")) return { profile: approvedProfile, revision: "review-one", packages: "", shells: "" };
    return { id: "build-1", state: "Queued" };
  });
  const profile = JSON.stringify([{ id: "Elsa.Http", version: "3.10.3", features: [] }]);
  openProfile(`/admin/runtime-builder/image-builds/open#${new URLSearchParams({ profile })}`);

  const reset = await screen.findByRole("button", { name: "Start with Essentials" });
  expect(screen.getByRole("button", { name: "Review profile" })).toBeDisabled();
  await userEvent.click(reset);
  await userEvent.selectOptions(screen.getByRole("combobox", { name: "Approved package" }), "0");
  await userEvent.click(screen.getByRole("button", { name: "Add package" }));
  await userEvent.click(screen.getByRole("checkbox", { name: "Http" }));
  await userEvent.click(screen.getByRole("button", { name: "Review profile" }));
  await screen.findByText("Reviewed recipe · review-one");
  await userEvent.click(screen.getByRole("button", { name: "Build image" }));

  const [preview, build] = vi.mocked(apiRequest).mock.calls.filter(([, options]) => options?.method === "POST");
  expect(JSON.parse(String(preview[1]?.body))).toEqual(approvedProfile);
  expect(JSON.parse(String(build[1]?.body))).toEqual({
    profile: approvedProfile, revision: "review-one", requestId: expect.any(String)
  });
});

it("disables a reviewed build when its package leaves the approved catalog", async () => {
  const approved = { id: "Elsa.Http", version: "4.0.0", features: [] };
  const profile = JSON.stringify([approved]);
  vi.mocked(apiRequest).mockImplementation(async (path) => path.endsWith("/preview")
    ? { profile: { packages: [approved] }, revision: "review-one", packages: "", shells: "" }
    : { catalog: [approved], jobs: [] });
  const client = openProfile(`/admin/runtime-builder/image-builds/open#${new URLSearchParams({ profile })}`);

  await userEvent.click(await screen.findByRole("button", { name: "Review profile" }));
  await screen.findByText("Reviewed recipe · review-one");
  expect(screen.getByRole("button", { name: "Build image" })).toBeEnabled();
  act(() => { client.setQueryData(["runtime-image-builds", workspace.id], { catalog: [], jobs: [] }); });
  await screen.findByRole("button", { name: "Start with Essentials" });
  expect(screen.getByRole("button", { name: "Build image" })).toBeDisabled();
});

it("allows a Reader to review a profile while keeping build actions unavailable", async () => {
  workspace.role = "Reader";
  vi.mocked(apiRequest).mockResolvedValue({ catalog: [], jobs: [{ id: "build-1", state: "Queued" }] });
  openProfile("/admin/runtime-builder/image-builds");

  expect(await screen.findByRole("button", { name: "Review profile" })).toBeEnabled();
  expect(screen.queryByRole("button", { name: "Build image" })).toBeNull();
  expect(screen.queryByRole("button", { name: "Cancel build" })).toBeNull();
});
