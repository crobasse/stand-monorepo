import { act, renderHook } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import type { ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useJobSSE } from "./useJobSSE";

class MockEventSource {
  static instances: MockEventSource[] = [];
  readonly url: string;
  onopen: (() => void) | null = null;
  onmessage: ((event: MessageEvent) => void) | null = null;
  onerror: (() => void) | null = null;
  closed = false;

  constructor(url: string) {
    this.url = url;
    MockEventSource.instances.push(this);
  }

  close() {
    this.closed = true;
  }

  emitMessage(payload: unknown) {
    this.onmessage?.(
      new MessageEvent("message", { data: JSON.stringify(payload) }),
    );
  }

  emitError() {
    this.onerror?.();
  }
}

describe("useJobSSE", () => {
  let queryClient: QueryClient;

  beforeEach(() => {
    vi.useFakeTimers();
    MockEventSource.instances = [];
    window.__env__ = { VITE_JOB_SERVICE_URL: "/api" };
    vi.stubGlobal("EventSource", MockEventSource);
    queryClient = new QueryClient();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
    delete window.__env__;
  });

  function createWrapper(client: QueryClient) {
    return function Wrapper({ children }: { children: ReactNode }) {
      return (
        <QueryClientProvider client={client}>{children}</QueryClientProvider>
      );
    };
  }

  it("keeps existing streams open when adding a new job id and only closes removed ones", () => {
    const { rerender, unmount } = renderHook(
      ({ ids }: { ids: string[] }) => useJobSSE(ids),
      {
        initialProps: { ids: ["job-1"] },
        wrapper: createWrapper(queryClient),
      },
    );

    expect(MockEventSource.instances).toHaveLength(1);
    const first = MockEventSource.instances[0];
    expect(first.url).toBe("/api/jobs/job-1/stream");

    rerender({ ids: ["job-1", "job-2"] });

    expect(MockEventSource.instances).toHaveLength(2);
    expect(first.closed).toBe(false);
    expect(MockEventSource.instances[1].url).toBe("/api/jobs/job-2/stream");

    rerender({ ids: ["job-2"] });
    expect(first.closed).toBe(true);
    expect(MockEventSource.instances[1].closed).toBe(false);

    unmount();
    expect(MockEventSource.instances[1].closed).toBe(true);
  });

  it("reconnects with exponential backoff on transient error", () => {
    renderHook(() => useJobSSE(["job-1"]), {
      wrapper: createWrapper(queryClient),
    });

    expect(MockEventSource.instances).toHaveLength(1);
    const first = MockEventSource.instances[0];

    act(() => {
      first.emitError();
    });
    expect(first.closed).toBe(true);

    // 1s initial backoff
    act(() => {
      vi.advanceTimersByTime(999);
    });
    expect(MockEventSource.instances).toHaveLength(1);

    act(() => {
      vi.advanceTimersByTime(1);
    });
    expect(MockEventSource.instances).toHaveLength(2);

    // 2s second backoff
    act(() => {
      MockEventSource.instances[1].emitError();
    });
    act(() => {
      vi.advanceTimersByTime(1999);
    });
    expect(MockEventSource.instances).toHaveLength(2);
    act(() => {
      vi.advanceTimersByTime(1);
    });
    expect(MockEventSource.instances).toHaveLength(3);
  });

  it("updates overrides including error and invalidates jobs query on terminal status", () => {
    const invalidateSpy = vi.spyOn(queryClient, "invalidateQueries");
    const { result } = renderHook(() => useJobSSE(["job-1"]), {
      wrapper: createWrapper(queryClient),
    });

    const source = MockEventSource.instances[0];
    act(() => {
      source.emitMessage({
        jobId: "job-1",
        status: "error",
        printed: 1,
        total: 3,
        error: "Imprimante hors ligne",
      });
    });

    expect(result.current["job-1"]).toEqual({
      status: "error",
      printed: 1,
      total: 3,
      error: "Imprimante hors ligne",
    });
    expect(source.closed).toBe(true);
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["jobs"] });
  });
});
