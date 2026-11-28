import { render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import ErrorBoundary from "./ErrorBoundary";

function CrashComponent(): never {
  throw new Error("Boom render failure");
}

describe("ErrorBoundary", () => {
  it("renders children normally when no error occurs", () => {
    render(
      <ErrorBoundary>
        <div>Contenu OK</div>
      </ErrorBoundary>,
    );
    expect(screen.getByText("Contenu OK")).toBeInTheDocument();
  });

  it("catches render errors and displays the French recovery screen", () => {
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});

    render(
      <ErrorBoundary>
        <CrashComponent />
      </ErrorBoundary>,
    );

    expect(screen.getByRole("alert")).toBeInTheDocument();
    expect(
      screen.getByText(/Une erreur est survenue dans l'interface/),
    ).toBeInTheDocument();
    expect(screen.getByText("Boom render failure")).toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Recharger la page" }),
    ).toBeInTheDocument();

    errorSpy.mockRestore();
  });
});
