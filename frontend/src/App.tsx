import { BrowserRouter, Navigate, Route, Routes } from "react-router-dom";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { TicketProvider } from "./context/ticket/TicketContext";
import ErrorBoundary from "./components/ErrorBoundary";
import NavBar from "./components/NavBar";
import { Toaster } from "./components/ui/sonner";
import Gallery from "./pages/Gallery";
import Jobs from "./pages/Jobs";
import Parameters from "./pages/Parameters";

const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      // Transient GET retries are handled with backoff inside the Axios interceptor.
      retry: false,
      refetchOnWindowFocus: false,
    },
  },
});

export default function App() {
  return (
    <ErrorBoundary>
      <QueryClientProvider client={queryClient}>
        <BrowserRouter>
          <TicketProvider>
            <div className="min-h-screen dark">
              <Toaster position="bottom-left" richColors />
              <NavBar />
              <Routes>
                <Route path="/" element={<Gallery />} />
                <Route path="/jobs" element={<Jobs />} />
                <Route path="/parameters" element={<Parameters />} />
                <Route path="*" element={<Navigate to="/" replace />} />
              </Routes>
            </div>
          </TicketProvider>
        </BrowserRouter>
      </QueryClientProvider>
    </ErrorBoundary>
  );
}
