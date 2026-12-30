/**
 * One basic-auth call to Forgejo's REST API, for the dynamic resources in this
 * directory. Errors name the method, path and status and nothing else: never
 * the headers, which carry a password.
 */

export interface ForgejoCredentials {
  username: string;
  password: string;
}

/** `path` is everything after `/api/v1`, already URL-encoded. */
export async function forgejoRequest(baseUrl: string, credentials: ForgejoCredentials, method: "GET" | "POST" | "PATCH", path: string, body?: unknown): Promise<unknown> {
  const response = await fetch(`${baseUrl.replace(/\/+$/, "")}/api/v1${path}`, {
    method,
    headers: {
      Authorization: `Basic ${Buffer.from(`${credentials.username}:${credentials.password}`).toString("base64")}`,
      ...(body === undefined ? {} : { "Content-Type": "application/json" }),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  if (!response.ok) {
    throw new Error(`Forgejo API ${method} ${path} failed: HTTP ${response.status}`);
  }
  if (text === "") return undefined;
  // Forgejo's web UI answers unknown paths with 200 and a page of HTML.
  if (!(response.headers.get("content-type") ?? "").includes("json")) {
    throw new Error(`Forgejo API ${method} ${path} did not answer with JSON (wrong base URL?)`);
  }
  return JSON.parse(text);
}
