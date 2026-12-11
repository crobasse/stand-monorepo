import { useEffect, useRef, useState, type FormEvent } from "react";
import { Download } from "lucide-react";
import { toast } from "sonner";
import { useTicket } from "@/context/ticket/TicketProvider";
import { getPhotosExportUrl } from "@/lib/axios";

export default function Parameters() {
  const { ticketNumber, setTicketNumber, maxTicketNumber, setMaxTicketNumber } =
    useTicket();
  const [draftInput, setDraftInput] = useState<string | null>(null);
  const [draftInputMax, setDraftInputMax] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);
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
    </main>
  );
}
