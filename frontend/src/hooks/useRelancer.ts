import { useCallback, useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { toast } from "sonner";
import { api } from "../lib/axios";
import type { Job, JobDetail, PostJobResponse } from "@/types/job";

export function useRelancer(
  onNewJob: (oldId: string, newJob: Job) => void,
  onNewActiveId: (id: string) => void,
) {
  const [pending, setPending] = useState<Set<string>>(() => new Set());
  const queryClient = useQueryClient();

  const relancer = useCallback(
    async (oldId: string) => {
      setPending((p) => new Set(p).add(oldId));
      try {
        const { data: detail } = await api.get<JobDetail>(
          `/jobs/${encodeURIComponent(oldId)}`,
        );
        const { data: created } = await api.post<PostJobResponse>("/jobs", {
          photos: detail.photos.map(({ photoStorageKey, copies }) => ({
            photoStorageKey,
            copies,
          })),
          ticketNumber: detail.ticketNumber,
        });
        const newJob: Job = {
          id: created.jobId,
          status: created.status ?? "queued",
          total: detail.total,
          printed: 0,
          retryCount: 0,
          createdAt: created.createdAt,
          updatedAt: created.createdAt,
          ticketNumber: detail.ticketNumber,
          error: null,
        };
        onNewJob(oldId, newJob);
        onNewActiveId(created.jobId);
        void queryClient.invalidateQueries({ queryKey: ["jobs"] });
        toast.success("Ticket relancé");
      } catch (error) {
        console.error(`Failed to relancer job ${oldId}`, error);
        toast.error("Erreur lors du relancement.");
      } finally {
        setPending((p) => {
          const s = new Set(p);
          s.delete(oldId);
          return s;
        });
      }
    },
    [onNewJob, onNewActiveId, queryClient],
  );

  return { relancer, pending };
}
