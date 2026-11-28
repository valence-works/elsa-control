import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { render, screen } from "@testing-library/react";
import { MemoryRouter, Route, Routes, useLocation } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { RuntimeImageBuildEntry, RuntimeImageBuildsPage } from "./RuntimeImageBuilds";

vi.mock("@/app/WorkspaceContextProvider", () => ({
  useWorkspaceContext: () => ({ selectedWorkspaceId: "workspace" })
}));

vi.mock("@/lib/api/httpClient", () => ({
  apiRequest: vi.fn().mockResolvedValue({ catalog: [], jobs: [] })
}));

afterEach(() => sessionStorage.clear());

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
