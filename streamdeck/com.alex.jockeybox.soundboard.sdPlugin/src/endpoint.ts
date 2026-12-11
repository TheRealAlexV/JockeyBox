import { readFileSync } from "node:fs";
import { join } from "node:path";

import type { EndpointConfig } from "./config.js";

/**
 * The endpoint the app publishes for its clients.
 *
 * TikBox and this plugin both defaulted to `127.0.0.1:17890` with no token. When
 * the app was token-protected - or happened to bind a different port - every
 * poll came back `401: unauthorized` and the state socket never authenticated.
 * The app now writes the port it actually bound and the token it requires; this
 * module reads that file so a pasted token is no longer the mechanism.
 */
export type PublishedEndpoint = { port: number; token: string };

/**
 * Mirrors the app's `AppPaths.Home`: `%APPDATA%\JockeyBox` on Windows, the XDG
 * config home elsewhere. Env is a parameter so the path logic is testable.
 */
export function endpointFilePath(env: NodeJS.ProcessEnv = process.env): string | null {
  if (env.APPDATA) return join(env.APPDATA, "JockeyBox", "api-endpoint.json");
  if (env.XDG_CONFIG_HOME) return join(env.XDG_CONFIG_HOME, "JockeyBox", "api-endpoint.json");
  const home = env.HOME ?? env.USERPROFILE;
  if (!home) return null;
  return join(home, ".config", "JockeyBox", "api-endpoint.json");
}

/** Validate whatever is in the file: a half-written or hand-edited one is ignored. */
export function parsePublishedEndpoint(raw: unknown): PublishedEndpoint | null {
  if (typeof raw !== "object" || raw === null) return null;
  const value = raw as { port?: unknown; token?: unknown };
  const port = typeof value.port === "number" ? Math.trunc(value.port) : Number.NaN;
  if (!Number.isInteger(port) || port < 1 || port > 65535) return null;
  return { port, token: typeof value.token === "string" ? value.token.trim() : "" };
}

/** Read and validate; a missing or unreadable file is simply "nothing published". */
export function readPublishedEndpoint(
  env: NodeJS.ProcessEnv = process.env,
  read: (path: string, encoding: "utf8") => string = (path, encoding) => readFileSync(path, encoding),
): PublishedEndpoint | null {
  const path = endpointFilePath(env);
  if (!path) return null;
  try {
    return parsePublishedEndpoint(JSON.parse(read(path, "utf8")));
  } catch {
    return null;
  }
}

/**
 * The published endpoint wins over the pasted one: the app knows the port it
 * bound and the token it enforces, while a saved value can only go stale. With
 * nothing published, the saved settings still work exactly as before.
 */
export function mergeEndpoint(
  settings: EndpointConfig,
  published: PublishedEndpoint | null,
): EndpointConfig {
  if (!published) return settings;
  return { port: published.port, token: published.token };
}
