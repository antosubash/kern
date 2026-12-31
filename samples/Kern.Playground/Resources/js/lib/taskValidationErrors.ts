export interface FormErrors {
  title: string | null;
  notes: string | null;
  form: string | null;
}

export const EMPTY_ERRORS: FormErrors = {
  title: null,
  notes: null,
  form: null,
};

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function firstString(value: unknown): string | null {
  if (typeof value === "string" && value.trim().length > 0) {
    return value;
  }
  if (Array.isArray(value)) {
    const first = value.find((entry): entry is string => typeof entry === "string");
    return first ?? null;
  }
  return null;
}

function readProperty(obj: object, key: string): unknown {
  for (const [entryKey, value] of Object.entries(obj)) {
    if (entryKey === key) {
      return value;
    }
  }
  return undefined;
}

export function parseValidationErrors(payload: unknown): FormErrors {
  if (!isRecord(payload)) {
    return {
      title: null,
      notes: null,
      form: "Unable to create task. Please check your input and try again.",
    };
  }

  let titleError: string | null = null;
  let notesError: string | null = null;
  let generalError: string | null = null;

  const rawErrors = readProperty(payload, "errors");
  if (isRecord(rawErrors)) {
    for (const [key, value] of Object.entries(rawErrors)) {
      const message = firstString(value);
      if (!message) {
        continue;
      }
      const normalized = key.toLowerCase();
      if (normalized === "title" || normalized === "$.title") {
        titleError = message;
      } else if (normalized === "notes" || normalized === "$.notes") {
        notesError = message;
      } else {
        generalError = generalError ? `${generalError} ${message}` : message;
      }
    }
  }

  if (!titleError && !notesError && !generalError) {
    generalError =
      firstString(readProperty(payload, "detail")) ??
      firstString(readProperty(payload, "title")) ??
      "Unable to create task. Please check your input and try again.";
  }

  return {
    title: titleError,
    notes: notesError,
    form: generalError,
  };
}
