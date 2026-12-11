import { useEffect, useRef, useState, type FormEvent } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { AlertTriangle, Download, RotateCcw, Trash2 } from "lucide-react";
import { toast } from "sonner";
import { useTicket } from "@/context/ticket/TicketProvider";
import {
  clearPendingJobs,
  clearS3Bucket,
  getPhotosExportUrl,
  resetStand,
} from "@/lib/axios";

type MaintenanceAction = "pending-jobs" | "s3" | "stand";

export default function Parameters() {
  const queryClient = useQueryClient();
  const {
    ticketNumber,
    setTicketNumber,
    maxTicketNumber,
    setMaxTicketNumber,
    clear: clearTicket,
  } = useTicket();
  const [draftInput, setDraftInput] = useState<string | null>(null);
  const [draftInputMax, setDraftInputMax] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);
  const [confirmAction, setConfirmAction] = useState<MaintenanceAction | null>(
    null,
  );
  const [busyAction, setBusyAction] = useState<MaintenanceAction | null>(null);
  const savedTimerRef = useRef<number | null>(null);

  const input = draftInput ?? String(ticketNumber);
  const inputMax = draftInputMax ?? String(maxTicketNumber);

  useEffect(() => {
    return () => {
      if (savedTimerRef.current !== null) {
        window.clearTimeout(savedTimerRef.current);
      }
    };
  }, []);

  function handleSave(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const parsed = Number.parseInt(input, 10);
    const maxParsed = Number.parseInt(inputMax, 10);

    if (
      !Number.isFinite(parsed) ||
      !Number.isFinite(maxParsed) ||
      parsed < 1 ||
      maxParsed < 1
    ) {
      toast.error(
        "Veuillez entrer des nombres entiers positifs (≥ 1) pour les deux champs.",
      );
      return;
    }

    if (parsed > maxParsed) {
      toast.error(
        "Le numéro de ticket actuel ne peut pas être supérieur au numéro de ticket max.",
      );
      return;
    }

    setTicketNumber(parsed);
    setMaxTicketNumber(maxParsed);
    setDraftInput(null);
    setDraftInputMax(null);
    setSaved(true);
    toast.success("Paramètres enregistrés avec succès !");

    if (savedTimerRef.current !== null) {
      window.clearTimeout(savedTimerRef.current);
    }
    savedTimerRef.current = window.setTimeout(() => {
      savedTimerRef.current = null;
      setSaved(false);
    }, 2000);
  }

  async function handleMaintenanceAction(action: MaintenanceAction) {
    setBusyAction(action);
    try {
      if (action === "pending-jobs") {
        const res = await clearPendingJobs();
        queryClient.removeQueries({ queryKey: ["jobs"] });
        await queryClient.invalidateQueries({ queryKey: ["jobs"] });
        toast.success(
          `Jobs en attente vidés (${res.deletedJobs} job(s), ${res.purgedMessages} message(s) RabbitMQ).`,
        );
      } else if (action === "s3") {
        const res = await clearS3Bucket();
        clearTicket();
        queryClient.removeQueries({ queryKey: ["photos"] });
        await queryClient.invalidateQueries({ queryKey: ["photos"] });
        toast.success(
          `Bucket S3 vidé (${res.deletedObjects} objet(s) supprimé(s)).`,
        );
      } else {
        const res = await resetStand();
        clearTicket();
        queryClient.removeQueries({ queryKey: ["photos"] });
        queryClient.removeQueries({ queryKey: ["jobs"] });
        await Promise.all([
          queryClient.invalidateQueries({ queryKey: ["photos"] }),
          queryClient.invalidateQueries({ queryKey: ["jobs"] }),
        ]);
        toast.success(
          `Stand vidé (${res.deletedObjects} objet(s) S3, ${res.deletedJobs} job(s), ${res.purgedMessages} message(s) purgés).`,
        );
      }
      setConfirmAction(null);
    } catch (error) {
      console.error(`Maintenance action '${action}' failed`, error);
      toast.error(
        "L'opération a échoué. Vérifiez que les services du stand sont démarrés.",
      );
    } finally {
      setBusyAction(null);
    }
  }

  return (
    <main className="p-6 px-12 max-w-2xl w-full mx-auto">
      <h1 className="text-xl font-semibold text-foreground mb-6 text-left">
        Paramètres
      </h1>

      <form
        onSubmit={handleSave}
        className="border border-border rounded-xl p-5 gap-5 flex flex-col w-full items-start text-left"
      >
        <div className="flex gap-1 w-full flex-col">
          <label
            htmlFor="ticket-number"
            className="text-sm font-medium text-foreground"
          >
            Numéro de ticket actuel
          </label>
          <p className="text-xs text-muted-foreground text-left">
            S&apos;incrémente automatiquement après chaque impression.
            Modifiez-le lors d&apos;un changement de carnet.
          </p>
          <input
            id="ticket-number"
            type="number"
            min={1}
            step={1}
            value={input}
            onChange={(e) => {
              setDraftInput(e.target.value);
              setSaved(false);
            }}
            className="w-full px-3 py-2 border border-input bg-background rounded-lg text-sm focus:outline-none focus:ring-1 focus:ring-ring shrink"
          />
        </div>

        <div className="flex gap-1 w-full flex-col">
          <label
            htmlFor="max-ticket-number"
            className="text-sm font-medium text-foreground"
          >
            Ticket Max
          </label>
          <p className="text-xs text-muted-foreground text-left">
            Numéro du dernier ticket du carnet. Modifiez-le lors d&apos;un
            changement de carnet.
          </p>
          <input
            id="max-ticket-number"
            type="number"
            min={1}
            step={1}
            value={inputMax}
            onChange={(e) => {
              setDraftInputMax(e.target.value);
              setSaved(false);
            }}
            className="w-full px-3 py-2 border border-input bg-background rounded-lg text-sm focus:outline-none focus:ring-1 focus:ring-ring shrink"
          />
        </div>

        <button
          type="submit"
          className="px-4 py-2 w-full rounded-lg text-sm font-medium bg-foreground text-background hover:bg-primary/80 transition-colors"
        >
          {saved ? "Enregistré" : "Enregistrer"}
        </button>
      </form>

      <section className="mt-6 border border-border rounded-xl p-5 gap-3 flex flex-col w-full items-start text-left">
        <div className="flex flex-col gap-1">
          <h2 className="text-sm font-medium text-foreground">
            Export des photos haute qualité
          </h2>
          <p className="text-xs text-muted-foreground">
            Télécharge une archive ZIP contenant l&apos;ensemble du dossier{" "}
            <code className="font-mono">full/</code> stocké sur le stand.
          </p>
        </div>
        <a
          href={getPhotosExportUrl()}
          download
          className="inline-flex items-center justify-center gap-2 px-4 py-2 w-full rounded-lg text-sm font-medium border border-border bg-secondary text-secondary-foreground hover:bg-secondary/80 transition-colors"
        >
          <Download size={16} />
          <span>Télécharger le ZIP (haute qualité)</span>
        </a>
      </section>

      <section className="mt-6 border border-destructive/40 rounded-xl p-5 gap-4 flex flex-col w-full items-start text-left">
        <div className="flex items-center gap-2 text-destructive">
          <AlertTriangle size={16} />
          <h2 className="text-sm font-medium">Maintenance du stand</h2>
        </div>

        {/* 1. Vider les jobs en attente */}
        <div className="w-full flex flex-col gap-2 pt-2 border-t border-border">
          <div className="flex items-start justify-between gap-4">
            <div className="flex flex-col gap-0.5">
              <span className="text-sm font-medium text-foreground">
                Vider les jobs en attente
              </span>
              <p className="text-xs text-muted-foreground">
                Supprime les impressions en attente / en cours et purge la file
                RabbitMQ. Les photos et l&apos;historique terminé sont
                conservés.
              </p>
            </div>
            {confirmAction !== "pending-jobs" && (
              <button
                type="button"
                disabled={busyAction !== null}
                onClick={() => setConfirmAction("pending-jobs")}
                className="shrink-0 inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg text-xs font-medium border border-border bg-secondary text-secondary-foreground hover:bg-secondary/80 disabled:opacity-50 transition-colors"
              >
                <Trash2 size={14} />
                <span>Vider la file</span>
              </button>
            )}
          </div>
          {confirmAction === "pending-jobs" && (
            <div className="flex items-center justify-between gap-3 rounded-lg bg-destructive/10 border border-destructive/30 px-3 py-2">
              <span className="text-xs text-foreground">
                Supprimer tous les jobs en attente et purger RabbitMQ ?
              </span>
              <div className="flex items-center gap-2 shrink-0">
                <button
                  type="button"
                  disabled={busyAction !== null}
                  onClick={() => setConfirmAction(null)}
                  className="px-2.5 py-1 rounded-md text-xs border border-border hover:bg-muted disabled:opacity-50"
                >
                  Annuler
                </button>
                <button
                  type="button"
                  disabled={busyAction !== null}
                  onClick={() => void handleMaintenanceAction("pending-jobs")}
                  className="px-2.5 py-1 rounded-md text-xs font-medium bg-destructive text-white hover:bg-destructive/90 disabled:opacity-50"
                >
                  {busyAction === "pending-jobs"
                    ? "Suppression…"
                    : "Confirmer"}
                </button>
              </div>
            </div>
          )}
        </div>

        {/* 2. Vider le bucket S3 */}
        <div className="w-full flex flex-col gap-2 pt-3 border-t border-border">
          <div className="flex items-start justify-between gap-4">
            <div className="flex flex-col gap-0.5">
              <span className="text-sm font-medium text-foreground">
                Vider le bucket S3
              </span>
              <p className="text-xs text-muted-foreground">
                Supprime définitivement toutes les photos (
                <code className="font-mono">full/</code> et{" "}
                <code className="font-mono">low/</code>) stockées dans RustFS.
                Pensez à exporter le ZIP avant.
              </p>
            </div>
            {confirmAction !== "s3" && (
              <button
                type="button"
                disabled={busyAction !== null}
                onClick={() => setConfirmAction("s3")}
                className="shrink-0 inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg text-xs font-medium border border-destructive/50 text-destructive hover:bg-destructive/10 disabled:opacity-50 transition-colors"
              >
                <Trash2 size={14} />
                <span>Vider S3</span>
              </button>
            )}
          </div>
          {confirmAction === "s3" && (
            <div className="flex items-center justify-between gap-3 rounded-lg bg-destructive/10 border border-destructive/30 px-3 py-2">
              <span className="text-xs text-foreground">
                Supprimer définitivement toutes les photos du bucket S3 ?
              </span>
              <div className="flex items-center gap-2 shrink-0">
                <button
                  type="button"
                  disabled={busyAction !== null}
                  onClick={() => setConfirmAction(null)}
                  className="px-2.5 py-1 rounded-md text-xs border border-border hover:bg-muted disabled:opacity-50"
                >
                  Annuler
                </button>
                <button
                  type="button"
                  disabled={busyAction !== null}
                  onClick={() => void handleMaintenanceAction("s3")}
                  className="px-2.5 py-1 rounded-md text-xs font-medium bg-destructive text-white hover:bg-destructive/90 disabled:opacity-50"
                >
                  {busyAction === "s3" ? "Suppression…" : "Confirmer"}
                </button>
              </div>
            </div>
          )}
        </div>

        {/* 3. Vider le stand (réinitialisation complète) */}
        <div className="w-full flex flex-col gap-2 pt-3 border-t border-border">
          <div className="flex items-start justify-between gap-4">
            <div className="flex flex-col gap-0.5">
              <span className="text-sm font-medium text-foreground">
                Vider le stand
              </span>
              <p className="text-xs text-muted-foreground">
                Réinitialisation complète : vide le bucket S3, supprime tous les
                jobs (en attente et historique), purge RabbitMQ et vide le
                panier en cours.
              </p>
            </div>
            {confirmAction !== "stand" && (
              <button
                type="button"
                disabled={busyAction !== null}
                onClick={() => setConfirmAction("stand")}
                className="shrink-0 inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg text-xs font-medium bg-destructive text-white hover:bg-destructive/90 disabled:opacity-50 transition-colors"
              >
                <RotateCcw size={14} />
                <span>Vider le stand</span>
              </button>
            )}
          </div>
          {confirmAction === "stand" && (
            <div className="flex items-center justify-between gap-3 rounded-lg bg-destructive/10 border border-destructive/30 px-3 py-2">
              <span className="text-xs text-foreground">
                Tout effacer (photos S3 + tous les jobs + files RabbitMQ) ?
              </span>
              <div className="flex items-center gap-2 shrink-0">
                <button
                  type="button"
                  disabled={busyAction !== null}
                  onClick={() => setConfirmAction(null)}
                  className="px-2.5 py-1 rounded-md text-xs border border-border hover:bg-muted disabled:opacity-50"
                >
                  Annuler
                </button>
                <button
                  type="button"
                  disabled={busyAction !== null}
                  onClick={() => void handleMaintenanceAction("stand")}
                  className="px-2.5 py-1 rounded-md text-xs font-medium bg-destructive text-white hover:bg-destructive/90 disabled:opacity-50"
                >
                  {busyAction === "stand"
                    ? "Réinitialisation…"
                    : "Confirmer tout effacer"}
                </button>
              </div>
            </div>
          )}
        </div>
      </section>
    </main>
  );
}
