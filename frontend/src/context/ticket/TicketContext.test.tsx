import { act, renderHook } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import type { ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { TicketProvider } from "./TicketContext";
import { useTicket } from "./TicketProvider";

function wrapper({ children }: { children: ReactNode }) {
  return (
    <MemoryRouter>
      <TicketProvider>{children}</TicketProvider>
    </MemoryRouter>
  );
}

describe("TicketContext", () => {
  beforeEach(() => {
    localStorage.clear();
  });

  afterEach(() => {
    vi.useRealTimers();
    localStorage.clear();
  });

  it("initializes ticketNumber to 1 and maxTicketNumber to 100 by default", () => {
    const { result } = renderHook(() => useTicket(), { wrapper });

    expect(result.current.ticketNumber).toBe(1);
    expect(result.current.maxTicketNumber).toBe(100);
    expect(result.current.ticket).toEqual({});
  });

  it("persists setTicketNumber to localStorage and clamps values >= 1", () => {
    const { result } = renderHook(() => useTicket(), { wrapper });

    act(() => {
      result.current.setTicketNumber(42);
    });

    expect(result.current.ticketNumber).toBe(42);
    expect(localStorage.getItem("ticketNumber")).toBe("42");

    act(() => {
      result.current.setTicketNumber(-5);
    });

    expect(result.current.ticketNumber).toBe(1);
    expect(localStorage.getItem("ticketNumber")).toBe("1");
  });

  it("increments, decrements, and clears photo quantities", () => {
    const { result } = renderHook(() => useTicket(), { wrapper });

    act(() => {
      result.current.increment("low/stand-a/photo1.jpg");
      result.current.increment("low/stand-a/photo1.jpg");
    });
    expect(result.current.getQty("low/stand-a/photo1.jpg")).toBe(2);

    act(() => {
      result.current.decrement("low/stand-a/photo1.jpg");
    });
    expect(result.current.getQty("low/stand-a/photo1.jpg")).toBe(1);

    act(() => {
      result.current.decrement("low/stand-a/photo1.jpg");
    });
    expect(result.current.getQty("low/stand-a/photo1.jpg")).toBe(0);
    expect(result.current.ticket).toEqual({});

    act(() => {
      result.current.increment("low/stand-a/photo2.jpg");
    });
    act(() => {
      result.current.clear();
    });
    expect(result.current.ticket).toEqual({});
  });

  it("handles corrupt localStorage gracefully without crashing", () => {
    localStorage.setItem("ticket", "{invalid-json");
    localStorage.setItem("ticketNumber", "abc");
    localStorage.setItem("maxTicketNumber", "-10");

    const { result } = renderHook(() => useTicket(), { wrapper });

    expect(result.current.ticket).toEqual({});
    expect(result.current.ticketNumber).toBe(1);
    expect(result.current.maxTicketNumber).toBe(100);
  });

  it("cancels pending redirect timer when unmounted", () => {
    vi.useFakeTimers();
    const clearTimeoutSpy = vi.spyOn(window, "clearTimeout");

    const { result, unmount } = renderHook(() => useTicket(), { wrapper });

    act(() => {
      result.current.setTicketNumber(100);
      result.current.setMaxTicketNumber(100);
    });

    act(() => {
      result.current.incrementTicketNumber();
    });

    expect(result.current.ticketNumber).toBe(101);
    unmount();
    expect(clearTimeoutSpy).toHaveBeenCalled();
  });
});
