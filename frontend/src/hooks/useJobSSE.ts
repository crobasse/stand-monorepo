import { useEffect, useMemo, useRef, useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { getApiBaseUrl } from "../lib/axios";
import {
  isJobStatus,
  isTerminalJobStatus,
  type Job,
  type JobSSEEvent,
} from "@/types/job";

export type JobOverrides = Record<string, Partial<Job>>;

const INITIAL_RECONNECT_DELAY_MS = 1_000;
const MAX_RECONNECT_DELAY_MS = 30_000;
const MAX_RECONNECT_ATTEMPTS = 8;

interface StreamState {
  source: EventSource | null;
  retryTimer: number | null;
  attempts: number;
}

export function useJobSSE(activeJobIds: string[]) {
  const [overrides, setOverrides] = useState<JobOverrides>({});
  const streamsRef = useRef<Record<string, StreamState>>({});
  const activeIdsRef = useRef<Set<string>>(new Set());
  const queryClient = useQueryClient();

  const normalizedKey = [...new Set(activeJobIds)].sort().join(",");
  const activeIds = useMemo(
    () => (normalizedKey ? normalizedKey.split(",") : []),
    [normalizedKey],
  );

  useEffect(() => {
    const nextActive = new Set(activeIds);
    activeIdsRef.current = nextActive;

    const closeStream = (id: string) => {
      const entry = streamsRef.current[id];
      if (!entry) return;
      if (entry.retryTimer !== null) {
        window.clearTimeout(entry.retryTimer);
      }
      entry.source?.close();
      delete streamsRef.current[id];
    };

    const clearOverride = (id: string) => {
      setOverrides((prev) => {
        if (!(id in prev)) return prev;
        const next = { ...prev };
        delete next[id];
        return next;
      });
    };

    // Close streams no longer requested
    for (const existingId of Object.keys(streamsRef.current)) {
      if (!nextActive.has(existingId)) {
        closeStream(existingId);
      }
    }

    const baseUrl = getApiBaseUrl();

    const connect = (id: string) => {
      if (!activeIdsRef.current.has(id)) return;

      const existing = streamsRef.current[id];
      if (existing?.source) return;

      const entry: StreamState = existing ?? {
        source: null,
        retryTimer: null,
        attempts: 0,
      };
      streamsRef.current[id] = entry;

      const url = `${baseUrl}/jobs/${encodeURIComponent(id)}/stream`;
      const es = new EventSource(url);
      entry.source = es;

      es.onopen = () => {
        entry.attempts = 0;
      };

      es.onmessage = (messageEvent) => {
        try {
          const parsed: unknown = JSON.parse(messageEvent.data);
          if (!parsed || typeof parsed !== "object") return;
          const event = parsed as Partial<JobSSEEvent>;
          if (!isJobStatus(event.status)) return;

          const status = event.status;
          setOverrides((prev) => {
            const next: JobOverrides = {};
            for (const [key, val] of Object.entries(prev)) {
              if (activeIdsRef.current.has(key)) {
                next[key] = val;
              }
            }
            next[id] = {
              status,
              ...(typeof event.printed === "number"
                ? { printed: event.printed }
                : {}),
              ...(typeof event.total === "number"
                ? { total: event.total }
                : {}),
              error: event.error ?? null,
            };
            return next;
          });

          if (isTerminalJobStatus(status)) {
            closeStream(id);
            void queryClient.invalidateQueries({ queryKey: ["jobs"] });
            void queryClient.invalidateQueries({ queryKey: ["job", id] });
          }
        } catch (err) {
          console.error("Failed to parse SSE event", err);
        }
      };

      es.onerror = () => {
        es.close();
        entry.source = null;

        if (!activeIdsRef.current.has(id)) {
          closeStream(id);
          return;
        }

        if (entry.attempts >= MAX_RECONNECT_ATTEMPTS) {
          console.warn(
            `SSE stream for job ${id} closed after ${MAX_RECONNECT_ATTEMPTS} retries.`,
          );
          closeStream(id);
          clearOverride(id);
          return;
        }

        const delayMs = Math.min(
          INITIAL_RECONNECT_DELAY_MS * 2 ** entry.attempts,
          MAX_RECONNECT_DELAY_MS,
        );
        entry.attempts += 1;

        entry.retryTimer = window.setTimeout(() => {
          entry.retryTimer = null;
          connect(id);
        }, delayMs);
      };
    };

    for (const id of activeIds) {
      if (!streamsRef.current[id]) {
        connect(id);
      }
    }
  }, [activeIds, queryClient]);

  // Close all open streams only on unmount
  useEffect(() => {
    return () => {
      activeIdsRef.current = new Set();
      for (const entry of Object.values(streamsRef.current)) {
        if (entry.retryTimer !== null) {
          window.clearTimeout(entry.retryTimer);
        }
        entry.source?.close();
      }
      streamsRef.current = {};
    };
  }, []);

  return useMemo(() => {
    const activeSet = new Set(activeIds);
    const visible: JobOverrides = {};
    for (const [id, value] of Object.entries(overrides)) {
      if (activeSet.has(id)) {
        visible[id] = value;
      }
    }
    return visible;
  }, [activeIds, overrides]);
}
