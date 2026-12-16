# CrossWatch setup

CrossWatch (`crosswatch.<root domain>`, manifests in
`kubernetes/apps/equestria/media/crosswatch`) keeps OIDC, the AI assistant and
its API tokens in `/config/config.json` and has no environment variables for
them. They are set once in the UI and live on the PVC, not in git. This page is
how to set them, and how to set them again if the volume is ever lost.

The one setting that does come from OpenBao is the config encryption key,
`clusters/equestria/apps/crosswatch/encryption-key`. Never replace it: the
existing `config.json`, and every backup of it, can only be read with that key.

**WatchState still owns Plex and Jellyfin play state.** Connect providers and
look around, but create no Plex/Jellyfin sync pairs here until WatchState is
retired, or both will write to the same servers.

## 1. Claim the administrator account, straight after deploy

Until someone sets a username and password, whoever opens the page first on the
LAN or an overlay becomes the administrator. Open the app and set them at once.
Keep this password: it is the way in when authentik is down.

## 2. Trust Traefik

Settings → UI Settings → Security, trusted proxies: `10.206.0.0/16` (the pod
network). The field is inside the collapsed network section, below the session
options. It is saved by the Settings page's main save, **not** by Save OIDC.
Reload and check the value is still there.

Do this before OIDC. Without it CrossWatch ignores `X-Forwarded-Proto`, sends
authentik an `http://` callback, and the login fails with "Redirect URI Error".
A `redirect_uri=http%3A` in that page's address means this setting is missing.

## 3. OIDC sign-in

The provider in authentik comes from `definition.yaml`, through the `system`
stack, which writes the issuer and client credentials to the Secret
`crosswatch-oidc-credentials` in `equestria`.

Settings → UI Settings → Security → OIDC sign-in:

| Field | Value |
|---|---|
| Issuer URL | the issuer from that Secret |
| Client ID | `crosswatch` |
| Client Secret | the client secret from that Secret |
| Scopes | `openid profile email` |
| Button label / icon | `Authentik` / authentik |
| Create logins on first sign-in | on |
| Allowed groups | `media-managers, family` (keep equal to `access_policy` in `definition.yaml`) |
| Groups claim | `groups` |
| New logins | Read-only, or Full access to let people change their own data |

Save, then **Link OIDC account** while signed in as the administrator. Skip the
link and your own OIDC login creates a second, non-administrator account.

## 4. AI assistant

Create an Anthropic API key for CrossWatch alone and record it in OpenBao at
`clusters/equestria/apps/crosswatch/ai-apikey`, field `token`, next to the n8n
and Windmill ones.

Settings → UI Settings → Security → AI help → Assistant in CrossWatch:

| Field | Value |
|---|---|
| AI provider | Other |
| Address | `https://api.anthropic.com/v1` |
| API key | the key above |
| Model | `claude-sonnet-5-5` |

Run **Test model**, then **Save and turn on**. CrossWatch does not read the key
from OpenBao, so a rotated key has to be pasted in again.

## 5. MCP, through toolport

Agents reach CrossWatch's read-only MCP endpoint (`/api/mcp`) as the
`crosswatch` server in toolport's `media` profile. It needs a token that
CrossWatch mints and shows once: Settings → UI Settings → Security → AI help →
Use your own AI app → Create token. Use the read-only (monitor) level; never
give toolport an administrator token.

Record it in OpenBao at `clusters/equestria/apps/crosswatch/mcp-token`, field
`token`, **before** toolport's `toolport-backends` ExternalSecret references
that path. That ExternalSecret carries every directly-called backend, and one
missing path stops all of them from refreshing.

Resetting sign-in with `CW_RESET_AUTH_ONCE` deletes all API tokens, so mint and
record a new one afterwards.
