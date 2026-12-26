/**
 * The admin-authenticated Forgejo API client, and the one thing it must never
 * do: put its credential into an error.
 *
 * The SDK's client is axios, and an AxiosError carries the whole request
 * `config` -- headers included, so the `Authorization: Basic ...` header with
 * the admin's password rides along on every failed call. With `throwOnError`
 * that error propagates out of the Pulumi program, and whatever reports the
 * failure (the CLI, the Kubernetes operator's Stack status) prints it.
 *
 * So every failure is rethrown as a {@link ForgejoRequestError}: method, URL
 * path, status and axios's code/message, and nothing else -- no headers, no
 * query string, no response body, and no `cause` pointing back at the
 * original error.
 */

import { type Client, createClient, createConfig } from "@llamaduck/forgejo-ts/client";

/** The parts of an AxiosError this module reads; axios is not a direct dependency. */
interface AxiosLikeError {
  isAxiosError: true;
  message?: string;
  code?: string;
  config?: { method?: string; url?: string; baseURL?: string };
  response?: { status?: number; statusText?: string };
}

function isAxiosLikeError(error: unknown): error is AxiosLikeError {
  return typeof error === "object" && error !== null && (error as { isAxiosError?: unknown }).isAxiosError === true;
}

/** The request's path alone -- no host, userinfo or query string. */
function requestPath(config: AxiosLikeError["config"]): string {
  if (!config?.url) return "<unknown path>";
  try {
    return new URL(config.url, config.baseURL || "http://unknown.invalid").pathname;
  } catch {
    return "<unparsable path>";
  }
}

/** A failed Forgejo API call, stripped of everything but what says why. */
export class ForgejoRequestError extends Error {
  readonly method: string;
  readonly path: string;
  readonly status: number | undefined;
  readonly code: string | undefined;

  constructor(method: string, path: string, status: number | undefined, code: string | undefined, detail: string) {
    super(`Forgejo API ${method} ${path} failed: ${status ? `HTTP ${status}` : (code ?? "no response")} (${detail})`);
    this.name = "ForgejoRequestError";
    this.method = method;
    this.path = path;
    this.status = status;
    this.code = code;
  }
}

/** Replace a failed request's error with one that cannot carry its headers. */
export function redactForgejoError(error: unknown): Error {
  if (!isAxiosLikeError(error)) {
    return new Error(`Forgejo API request failed: ${error instanceof Error ? error.message : String(error)}`);
  }
  const status = error.response?.status;
  const detail = [error.code, error.message].filter(Boolean).join(": ") || "no detail";
  return new ForgejoRequestError((error.config?.method ?? "request").toUpperCase(), requestPath(error.config), status, error.code, detail);
}

/**
 * A Forgejo API client that authenticates with basic auth.
 *
 * `baseURL` must end in `/api/v1`; see the caller in ./forgejo-renovate.ts.
 */
export function createForgejoAdminClient(baseURL: string, username: string, password: string): Client {
  const client = createClient(
    createConfig({
      baseURL,
      headers: {
        // `token <...>` is what an API token would use; basic auth is what
        // Forgejo requires for the admin routes this reaches.
        Authorization: `Basic ${Buffer.from(`${username}:${password}`).toString("base64")}`,
      },
    }),
  );
  // A response interceptor's rejection handler sees every failure -- HTTP
  // errors and the ones with no response at all (DNS, refused, timeout) --
  // before the SDK rethrows it.
  client.instance.interceptors.response.use(undefined, (error: unknown) => Promise.reject(redactForgejoError(error)));
  return client;
}
