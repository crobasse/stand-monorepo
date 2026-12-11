import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { TicketProvider } from "@/context/ticket/TicketContext";
import * as axiosLib from "@/lib/axios";
import Parameters from "./Parameters";

function renderParameters() {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false } },
  });

  return render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter>
        <TicketProvider>
          <Parameters />
        </TicketProvider>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe("Parameters maintenance actions", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    localStorage.clear();
  });

  it("clears pending jobs after two-step confirmation", async () => {
    const spy = vi
      .spyOn(axiosLib, "clearPendingJobs")
      .mockResolvedValueOnce({ deletedJobs: 2, purgedMessages: 3 });

    const user = userEvent.setup();
    renderParameters();

    await user.click(screen.getByRole("button", { name: /Vider la file/i }));
    expect(spy).not.toHaveBeenCalled();

    await user.click(screen.getByRole("button", { name: /^Confirmer$/i }));
    await waitFor(() => expect(spy).toHaveBeenCalledTimes(1));
  });

  it("clears S3 bucket after two-step confirmation", async () => {
    const spy = vi
      .spyOn(axiosLib, "clearS3Bucket")
      .mockResolvedValueOnce({ deletedObjects: 12 });

    const user = userEvent.setup();
    renderParameters();

    await user.click(screen.getByRole("button", { name: /Vider S3/i }));
    expect(spy).not.toHaveBeenCalled();

    await user.click(screen.getByRole("button", { name: /^Confirmer$/i }));
    await waitFor(() => expect(spy).toHaveBeenCalledTimes(1));
  });

  it("resets the entire stand after two-step confirmation", async () => {
    const spy = vi
      .spyOn(axiosLib, "resetStand")
      .mockResolvedValueOnce({
        deletedObjects: 10,
        deletedJobs: 4,
        purgedMessages: 5,
      });

    const user = userEvent.setup();
    renderParameters();

    await user.click(screen.getByRole("button", { name: /Vider le stand/i }));
    expect(spy).not.toHaveBeenCalled();

    await user.click(
      screen.getByRole("button", { name: /Confirmer tout effacer/i }),
    );
    await waitFor(() => expect(spy).toHaveBeenCalledTimes(1));
  });

  it("cancels confirmation without calling API", async () => {
    const spy = vi.spyOn(axiosLib, "resetStand");

    const user = userEvent.setup();
    renderParameters();

    await user.click(screen.getByRole("button", { name: /Vider le stand/i }));
    await user.click(screen.getByRole("button", { name: /Annuler/i }));

    expect(spy).not.toHaveBeenCalled();
    expect(
      screen.getByRole("button", { name: /Vider le stand/i }),
    ).toBeInTheDocument();
  });
});
