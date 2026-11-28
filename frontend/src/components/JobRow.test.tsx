import { render, screen } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { describe, expect, it, vi } from "vitest";
import type { Job, JobDetail } from "@/types/job";
import { api } from "@/lib/axios";
import JobRow from "./JobRow";

function renderRow(job: Job, detail?: JobDetail) {
  if (detail) {
    vi.spyOn(api, "get").mockResolvedValue({ data: detail });
  }
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false } },
  });
  return render(
    <QueryClientProvider client={client}>
      <table>
        <tbody>
          <JobRow job={job} onRelancer={vi.fn()} relancerPending={false} />
        </tbody>
      </table>
    </QueryClientProvider>,
  );
}

describe("JobRow & JobPhotoPreview", () => {
  it("displays error reason and uses thumbnailUrl for preview images", async () => {
    const job: Job = {
      id: "11111111-1111-1111-1111-111111111111",
      status: "error",
      total: 2,
      printed: 1,
      retryCount: 1,
      ticketNumber: 42,
      createdAt: "2026-11-28T10:00:00Z",
      updatedAt: "2026-11-28T10:01:00Z",
      error: "Bourrage papier détecté",
    };

    const detail: JobDetail = {
      ...job,
      photos: [
        {
          photoStorageKey: "full/stand-a/img1.jpg",
          copies: 2,
          url: "http://localhost/photostand/full/stand-a/img1.jpg",
          thumbnailUrl: "http://localhost/photostand/low/stand-a/img1.jpg",
        },
      ],
    };

    renderRow(job, detail);

    expect(screen.getByText("#42")).toBeInTheDocument();
    expect(screen.getByText("Erreur")).toBeInTheDocument();
    expect(screen.getByText("Bourrage papier détecté")).toBeInTheDocument();

    const img = await screen.findByAltText("full/stand-a/img1.jpg");
    expect(img).toHaveAttribute(
      "src",
      "http://localhost/photostand/low/stand-a/img1.jpg",
    );
    expect(screen.getByText("1 photo · 2 tirages")).toBeInTheDocument();
  });

  it("renders archived status badge and disables archive button", () => {
    const job: Job = {
      id: "22222222-2222-2222-2222-222222222222",
      status: "archived",
      total: 1,
      printed: 1,
      retryCount: 0,
      ticketNumber: 7,
      createdAt: "2026-11-28T10:00:00Z",
      updatedAt: "2026-11-28T10:01:00Z",
    };

    vi.spyOn(api, "get").mockResolvedValue({ data: { ...job, photos: [] } });
    renderRow(job);

    expect(screen.getByText("Archivé")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Archiver" })).toBeDisabled();
  });
});
