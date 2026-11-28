import { Component, type ErrorInfo, type ReactNode } from "react";

interface Props {
  children: ReactNode;
}

interface State {
  hasError: boolean;
  errorMessage: string | null;
}

export default class ErrorBoundary extends Component<Props, State> {
  state: State = {
    hasError: false,
    errorMessage: null,
  };

  static getDerivedStateFromError(error: Error): State {
    return {
      hasError: true,
      errorMessage: error.message || "Erreur inattendue",
    };
  }

  componentDidCatch(error: Error, info: ErrorInfo) {
    console.error("Unhandled UI error caught by ErrorBoundary", {
      error,
      componentStack: info.componentStack,
    });
  }

  private handleReload = () => {
    window.location.reload();
  };

  private handleReset = () => {
    this.setState({ hasError: false, errorMessage: null });
    window.location.assign("/");
  };

  render() {
    if (this.state.hasError) {
      return (
        <div
          role="alert"
          className="min-h-screen dark flex flex-col items-center justify-center gap-4 p-6 bg-background text-foreground"
        >
          <div className="max-w-md w-full rounded-xl border border-border bg-card p-6 space-y-4 text-center">
            <h1 className="text-xl font-semibold">
              Une erreur est survenue dans l&apos;interface
            </h1>
            <p className="text-sm text-muted-foreground">
              L&apos;application a rencontré un problème inattendu. Vous pouvez
              recharger la page ou retourner à la galerie.
            </p>
            {this.state.errorMessage && (
              <p className="text-xs font-mono text-red-400 break-words bg-stone-950/60 rounded-lg p-2">
                {this.state.errorMessage}
              </p>
            )}
            <div className="flex items-center justify-center gap-3 pt-2">
              <button
                type="button"
                onClick={this.handleReload}
                className="px-4 py-2 rounded-lg text-sm font-medium bg-blue-600 text-white hover:bg-blue-700 transition-colors"
              >
                Recharger la page
              </button>
              <button
                type="button"
                onClick={this.handleReset}
                className="px-4 py-2 rounded-lg text-sm font-medium border border-border hover:bg-muted transition-colors"
              >
                Retour à la galerie
              </button>
            </div>
          </div>
        </div>
      );
    }

    return this.props.children;
  }
}
