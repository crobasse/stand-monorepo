import { useMutation, useQueryClient } from "@tanstack/react-query";
import { toast } from "sonner";
import { api } from "../lib/axios";

export default function useArchiveJob(jobId: string) {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async () => {
      await api.patch(`/jobs/${encodeURIComponent(jobId)}/archive`);
    },
    onError: (error) => {
      toast.error("Erreur lors de l'archivage du job. Réessayez.");
      console.error(`Failed to archive job ${jobId}`, error);
    },
    onSuccess: () => {
      toast.success("Job archivé avec succès.");
      void queryClient.invalidateQueries({ queryKey: ["jobs"] });
      void queryClient.invalidateQueries({ queryKey: ["job", jobId] });
    },
    throwOnError: false,
  });
}
