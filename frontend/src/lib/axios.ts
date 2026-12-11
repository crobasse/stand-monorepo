import axios, {
  AxiosError,
  type InternalAxiosRequestConfig,
} from "axios";
import type { PhotosResponse } from "../hooks/usePhotos";

declare global {
  interface Window {
    __env__?: Record<string, string>;
  }
}

const REQUEST_TIMEOUT_MS = 15_000;
const MAX_GET_RETRIES = 2;
const BASE_RETRY_DELAY_MS = 300;

interface RetryableRequestConfig extends InternalAxiosRequestConfig {
  __retryCount?: number;
}

export function getEnv(key: string): string {
  const runtimeValue = window.__env__?.[key];
  if (typeof runtimeValue === "string" && runtimeValue.trim().length > 0) {
    return runtimeValue.trim();
  }
  const buildValue = import.meta.env[key];
  if (typeof buildValue === "string" && buildValue.trim().length > 0) {
    return buildValue.trim();
  }
  return "";
}

/**
 * Returns the normalized API base URL with no trailing slash.
 * Returns "" for root-relative usage so `${getApiBaseUrl()}/jobs/...` never yields `//jobs/...`.
 */
export function getApiBaseUrl(): string {
  const raw = getEnv("VITE_JOB_SERVICE_URL");
  if (!raw || raw === "/") {
    return "";
  }
  return raw.replace(/\/+$/, "");
}

export function getPhotosExportUrl(): string {
  return `${getApiBaseUrl()}/photos/export`;
}

export function getNumberEnv(
  key: string,
  fallback: number,
  min = 1000,
): number {
  const raw = getEnv(key);
  if (!raw) return fallback;
  const parsed = Number.parseInt(raw, 10);
  if (!Number.isFinite(parsed) || parsed < min) {
    return fallback;
  }
  return parsed;
}

export function createRequestId(): string {
  if (
    typeof crypto !== "undefined" &&
    typeof crypto.randomUUID === "function"
  ) {
    return crypto.randomUUID();
  }
  // Fallback for non-HTTPS LAN origins where crypto.randomUUID may be unavailable.
  const bytes = new Uint8Array(16);
  if (
    typeof crypto !== "undefined" &&
    typeof crypto.getRandomValues === "function"
  ) {
    crypto.getRandomValues(bytes);
  } else {
    for (let i = 0; i < bytes.length; i++) {
      bytes[i] = Math.floor(Math.random() * 256);
    }
  }
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join(
    "",
  );
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

function isRetriableGetError(error: AxiosError): boolean {
  if (axios.isCancel(error)) return false;
  const config = error.config as RetryableRequestConfig | undefined;
  if (!config) return false;
  if ((config.method ?? "get").toLowerCase() !== "get") return false;
  if (config.signal?.aborted) return false;

  const status = error.response?.status;
  if (status === undefined) {
    // Network failure or timeout
    return true;
  }
  return status === 408 || status === 429 || status >= 500;
}

function waitForRetry(delayMs: number, signal?: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    if (signal?.aborted) {
      reject(new axios.CanceledError("Request aborted"));
      return;
    }
    const timer = window.setTimeout(() => {
      signal?.removeEventListener("abort", onAbort);
      resolve();
    }, delayMs);

    function onAbort() {
      window.clearTimeout(timer);
      reject(new axios.CanceledError("Request aborted"));
    }

    signal?.addEventListener("abort", onAbort, { once: true });
  });
}

export const api = axios.create({
  baseURL: getApiBaseUrl() || "/",
  timeout: REQUEST_TIMEOUT_MS,
});

api.interceptors.request.use((config) => {
  if (!config.headers.has("X-Request-ID")) {
    config.headers.set("X-Request-ID", createRequestId());
  }
  return config;
});

api.interceptors.response.use(
  (response) => response,
  async (error: unknown) => {
    if (!axios.isAxiosError(error) || !isRetriableGetError(error)) {
      return Promise.reject(error);
    }

    const config = error.config as RetryableRequestConfig;
    const retryCount = config.__retryCount ?? 0;
    if (retryCount >= MAX_GET_RETRIES) {
      return Promise.reject(error);
    }

    config.__retryCount = retryCount + 1;
    const jitter = Math.floor(Math.random() * 100);
    const delayMs = BASE_RETRY_DELAY_MS * 2 ** retryCount + jitter;

    await waitForRetry(delayMs, config.signal as AbortSignal | undefined);
    return api.request(config);
  },
);

export async function fetchPhotosCompat(
  offset: number,
  limit: number,
  signal?: AbortSignal,
): Promise<PhotosResponse> {
  const { data } = await api.get<PhotosResponse>("/photos", {
    params: { limit, offset },
    signal,
  });

  if (!data || !Array.isArray(data.photos)) {
    throw new Error(
      "Réponse du serveur invalide lors du chargement des photos.",
    );
  }

  return data;
}

export interface ClearPhotosResponse {
  deletedObjects: number;
}

export interface ClearPendingJobsResponse {
  deletedJobs: number;
  purgedMessages: number;
}

export interface ResetStandResponse {
  deletedObjects: number;
  deletedJobs: number;
  purgedMessages: number;
}

export async function clearS3Bucket(): Promise<ClearPhotosResponse> {
  const { data } = await api.delete<ClearPhotosResponse>("/photos", {
    timeout: 60_000,
  });
  return data;
}

export async function clearPendingJobs(): Promise<ClearPendingJobsResponse> {
  const { data } = await api.delete<ClearPendingJobsResponse>("/jobs/pending", {
    timeout: 30_000,
  });
  return data;
}

export async function resetStand(): Promise<ResetStandResponse> {
  const { data } = await api.post<ResetStandResponse>(
    "/admin/reset",
    undefined,
    { timeout: 60_000 },
  );
  return data;
}
