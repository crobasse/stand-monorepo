import {
  useState,
  useEffect,
  useCallback,
  useMemo,
  useRef,
  type ReactNode,
} from "react";
import { useNavigate } from "react-router-dom";
import { toast } from "sonner";
import type { Ticket } from "@/types/ticket";
import { TicketContext } from "./TicketProvider";

const TICKET_NUMBER_STORAGE_KEY = "ticketNumber";
const MAX_TICKET_BOOK_STORAGE_KEY = "maxTicketNumber";
const TICKET_STORAGE_KEY = "ticket";

const DEFAULT_TICKET_NUMBER = 1;
const DEFAULT_MAX_TICKET_NUMBER = 100;

function safeGetItem(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

function safeSetItem(key: string, value: string): void {
  try {
    localStorage.setItem(key, value);
  } catch (error) {
    console.warn(`Unable to persist ${key} to localStorage`, error);
  }
}

function safeRemoveItem(key: string): void {
  try {
    localStorage.removeItem(key);
  } catch (error) {
    console.warn(`Unable to remove ${key} from localStorage`, error);
  }
}

function readPositiveInt(key: string, fallback: number): number {
  const raw = safeGetItem(key);
  if (!raw) return fallback;
  const parsed = Number.parseInt(raw, 10);
  return Number.isFinite(parsed) && parsed >= 1 ? parsed : fallback;
}

function readTicket(): Ticket {
  const stored = safeGetItem(TICKET_STORAGE_KEY);
  if (!stored) return {};
  try {
    const parsed: unknown = JSON.parse(stored);
    if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) {
      return {};
    }
    const sanitized: Ticket = {};
    for (const [k, v] of Object.entries(parsed)) {
      if (typeof v === "number" && Number.isInteger(v) && v > 0) {
        sanitized[k] = v;
      }
    }
    return sanitized;
  } catch {
    return {};
  }
}

export interface TicketContextValue {
  ticket: Ticket;
  increment: (key: string) => void;
  decrement: (key: string) => void;
  getQty: (key: string) => number;
  clear: () => void;
  ticketNumber: number;
  setTicketNumber: (n: number) => void;
  incrementTicketNumber: () => void;
  maxTicketNumber: number;
  setMaxTicketNumber: (n: number) => void;
}

export function TicketProvider({
  children,
}: Readonly<{ children: ReactNode }>) {
  const [ticket, setTicket] = useState<Ticket>(readTicket);
  const [ticketNumber, setTicketNumberState] = useState<number>(() =>
    readPositiveInt(TICKET_NUMBER_STORAGE_KEY, DEFAULT_TICKET_NUMBER),
  );
  const [maxTicketNumber, setMaxTicketNumberState] = useState<number>(() =>
    readPositiveInt(MAX_TICKET_BOOK_STORAGE_KEY, DEFAULT_MAX_TICKET_NUMBER),
  );

  const navigate = useNavigate();
  const ticketNumberRef = useRef(ticketNumber);
  const maxTicketNumberRef = useRef(maxTicketNumber);
  const redirectTimerRef = useRef<number | null>(null);

  useEffect(() => {
    ticketNumberRef.current = ticketNumber;
  }, [ticketNumber]);

  useEffect(() => {
    maxTicketNumberRef.current = maxTicketNumber;
  }, [maxTicketNumber]);

  useEffect(() => {
    safeSetItem(TICKET_STORAGE_KEY, JSON.stringify(ticket));
  }, [ticket]);

  useEffect(() => {
    return () => {
      if (redirectTimerRef.current !== null) {
        window.clearTimeout(redirectTimerRef.current);
      }
    };
  }, []);

  const increment = useCallback((key: string) => {
    setTicket((t) => ({ ...t, [key]: (t[key] ?? 0) + 1 }));
  }, []);

  const decrement = useCallback((key: string) => {
    setTicket((t) => {
      const current = t[key] ?? 0;
      if (current <= 1) {
        const next = { ...t };
        delete next[key];
        return next;
      }
      return { ...t, [key]: current - 1 };
    });
  }, []);

  const getQty = useCallback((key: string) => ticket[key] ?? 0, [ticket]);

  const clear = useCallback(() => {
    safeRemoveItem(TICKET_STORAGE_KEY);
    setTicket({});
  }, []);

  const setTicketNumberValue = useCallback((n: number) => {
    const clamped = Math.max(1, Math.trunc(n));
    ticketNumberRef.current = clamped;
    setTicketNumberState(clamped);
    safeSetItem(TICKET_NUMBER_STORAGE_KEY, String(clamped));
  }, []);

  const setMaxTicketNumberValue = useCallback((n: number) => {
    const clamped = Math.max(1, Math.trunc(n));
    maxTicketNumberRef.current = clamped;
    setMaxTicketNumberState(clamped);
    safeSetItem(MAX_TICKET_BOOK_STORAGE_KEY, String(clamped));
  }, []);

  const incrementTicketNumber = useCallback(() => {
    const current = ticketNumberRef.current;
    const max = maxTicketNumberRef.current;
    setTicketNumberValue(current + 1);

    if (current >= max) {
      if (redirectTimerRef.current !== null) {
        window.clearTimeout(redirectTimerRef.current);
      }
      redirectTimerRef.current = window.setTimeout(() => {
        redirectTimerRef.current = null;
        toast.info(
          "Vous avez utilisé le dernier ticket disponible, veuillez prendre un nouveau carnet et changer les paramètres.",
        );
        navigate("/parameters");
      }, 2000);
    }
  }, [navigate, setTicketNumberValue]);

  const value = useMemo<TicketContextValue>(
    () => ({
      ticket,
      increment,
      decrement,
      getQty,
      clear,
      ticketNumber,
      setTicketNumber: setTicketNumberValue,
      incrementTicketNumber,
      maxTicketNumber,
      setMaxTicketNumber: setMaxTicketNumberValue,
    }),
    [
      ticket,
      increment,
      decrement,
      getQty,
      clear,
      ticketNumber,
      setTicketNumberValue,
      incrementTicketNumber,
      maxTicketNumber,
      setMaxTicketNumberValue,
    ],
  );

  return (
    <TicketContext.Provider value={value}>{children}</TicketContext.Provider>
  );
}
