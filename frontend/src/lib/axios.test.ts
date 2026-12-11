import { afterEach, describe, expect, it, vi } from "vitest";
import {
  api,
  createRequestId,
  fetchPhotosCompat,
  getApiBaseUrl,
  getEnv,
  getNumberEnv,
  getPhotosExportUrl,
} from "./axios";

describe("axios utilities & env resolution", () => {
  afterEach(() => {
    delete window.__env__;
  });

  it("reads runtime window.__env__ values with trimming", () => {
    window.__env__ = {
      VITE_JOB_SERVICE_URL: "  /api/  ",
      VITE_PHOTO_REFRESH_INTERVAL: " 15000 ",
    };

    expect(getEnv("VITE_JOB_SERVICE_URL")).toBe("/api/");
    expect(getApiBaseUrl()).toBe("/api");
    expect(getNumberEnv("VITE_PHOTO_REFRESH_INTERVAL", 10_000)).toBe(15_000);
  });

  it("normalizes empty or root slash base URL to empty string", () => {
    window.__env__ = { VITE_JOB_SERVICE_URL: "/" };
    expect(getApiBaseUrl()).toBe("");
    expect(getPhotosExportUrl()).toBe("/photos/export");

    window.__env__ = { VITE_JOB_SERVICE_URL: "http://192.168.1.50:8080///" };
    expect(getApiBaseUrl()).toBe("http://192.168.1.50:8080");
    expect(getPhotosExportUrl()).toBe("http://192.168.1.50:8080/photos/export");

    window.__env__ = { VITE_JOB_SERVICE_URL: "/api/" };
    expect(getPhotosExportUrl()).toBe("/api/photos/export");
  });

  it("falls back when numeric runtime env is invalid or below minimum", () => {
    window.__env__ = { VITE_PHOTO_REFRESH_INTERVAL: "not-a-number" };
    expect(getNumberEnv("VITE_PHOTO_REFRESH_INTERVAL", 10_000)).toBe(10_000);

    window.__env__ = { VITE_PHOTO_REFRESH_INTERVAL: "200" };
    expect(getNumberEnv("VITE_PHOTO_REFRESH_INTERVAL", 10_000, 1000)).toBe(
      10_000,
    );
  });

  it("generates a UUID-shaped X-Request-ID even when crypto.randomUUID is unavailable", () => {
    const id = createRequestId();
    expect(id).toMatch(
      /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i,
    );
  });

  it("fetchPhotosCompat returns valid data and forwards AbortSignal", async () => {
    const controller = new AbortController();
    const getSpy = vi.spyOn(api, "get").mockResolvedValueOnce({
      data: {
        photos: [{ key: "low/stand-a/img1.jpg", url: "http://example/1.jpg" }],
        total: 1,
      },
    });

    const result = await fetchPhotosCompat(0, 20, controller.signal);

    expect(result.total).toBe(1);
    expect(result.photos).toHaveLength(1);
    expect(getSpy).toHaveBeenCalledWith("/photos", {
      params: { limit: 20, offset: 0 },
      signal: controller.signal,
    });
  });

  it("fetchPhotosCompat throws when server returns an invalid payload", async () => {
    vi.spyOn(api, "get").mockResolvedValueOnce({ data: {} });

    await expect(fetchPhotosCompat(0, 20)).rejects.toThrow(
      /Réponse du serveur invalide/,
    );
  });
});
