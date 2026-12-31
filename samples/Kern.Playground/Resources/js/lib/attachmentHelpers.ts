export interface PresignResponse {
  readonly uploadId: string;
  readonly objectKey: string;
  readonly safeFileName: string;
  readonly uploadUrl: string;
  readonly method: string;
  readonly contentType: string;
  readonly declaredSize: number;
  readonly expiresAt: string;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

export function extractProblemMessage(payload: unknown, fallback: string): string {
  if (!isRecord(payload)) {
    return fallback;
  }

  const rawErrors = payload["errors"];
  if (isRecord(rawErrors)) {
    const messages: string[] = [];
    for (const value of Object.values(rawErrors)) {
      if (Array.isArray(value)) {
        for (const item of value) {
          if (typeof item === "string" && item.trim().length > 0) {
            messages.push(item);
          }
        }
      } else if (typeof value === "string" && value.trim().length > 0) {
        messages.push(value);
      }
    }
    if (messages.length > 0) {
      return messages.join(" ");
    }
  }

  const detail = payload["detail"];
  if (typeof detail === "string" && detail.trim().length > 0) {
    return detail;
  }

  const error = payload["error"];
  if (typeof error === "string" && error.trim().length > 0) {
    return error;
  }

  return fallback;
}

export function formatBytes(bytes: number): string {
  if (bytes >= 1024 * 1024) {
    return `${(bytes / (1024 * 1024)).toFixed(1)} MiB`;
  }
  if (bytes >= 1024) {
    return `${(bytes / 1024).toFixed(1)} KiB`;
  }
  return `${bytes} B`;
}

export function formatUtcTimestamp(iso: string): string {
  const parsed = new Date(iso);
  if (Number.isNaN(parsed.getTime())) {
    return iso;
  }
  return parsed.toISOString().slice(0, 16).replace("T", " ");
}

export function parsePresignResponse(payload: unknown): PresignResponse | null {
  if (!isRecord(payload)) {
    return null;
  }

  const uploadId = payload["uploadId"];
  const objectKey = payload["objectKey"];
  const safeFileName = payload["safeFileName"];
  const uploadUrl = payload["uploadUrl"];
  const method = payload["method"];
  const contentType = payload["contentType"];
  const declaredSize = payload["declaredSize"];
  const expiresAt = payload["expiresAt"];

  if (
    typeof uploadId !== "string" ||
    typeof objectKey !== "string" ||
    typeof safeFileName !== "string" ||
    typeof uploadUrl !== "string" ||
    typeof method !== "string" ||
    typeof contentType !== "string" ||
    typeof declaredSize !== "number" ||
    typeof expiresAt !== "string"
  ) {
    return null;
  }

  return {
    uploadId,
    objectKey,
    safeFileName,
    uploadUrl,
    method,
    contentType,
    declaredSize,
    expiresAt,
  };
}
