# leaving-soon

A one-page review of what Maintainerr is about to delete. It shows one title
at a time from the **Leaving Soon** collections, so everyone in the house can
keep what they want before it goes.

- URL: `https://leaving-soon.<root domain>` (internal gateway: LAN and tailnet only)
- Who can use it: authentik groups `family` and `friends`, the same as Jellyfin
- Code: `kubernetes/apps/equestria/media/leaving-soon/` — `resources/App.cs` is the
  whole app, a .NET single-file web app run from a ConfigMap on the stock SDK image

## What the buttons do

| Button | Swipe | Effect in Jellyfin | Who it hides the title from |
| --- | --- | --- | --- |
| Skip | up | none | you, for this visit only (kept in the browser) |
| Ignore | left | adds it to your private playlist **Ignored** | you |
| Save | right | adds it to your private playlist **Saved** | everyone |

On a desktop, the arrow keys do the same (→ Save, ← Ignore, ↑ or Space Skip).

The **Movies & TV / Movies / TV** switch at the top limits which titles are
shown and counted. It works entirely in the browser, which remembers the choice
between visits. It does not filter My picks.

**Save is what keeps a title.** The Leaving Soon rule groups (Movies and TV)
exclude any title in a playlist named `Saved`, whoever owns it (condition
`Jellyfin.playlist_names NOT_CONTAINS Saved`; Maintainerr reads every user's
playlists, private ones too). That condition lives in Maintainerr, not in git,
so rename the playlist in both places or saves stop protecting anything. The
rules also still exclude Jellyfin favorites, but the app no longer reads or sets
them. At Maintainerr's next rule run the title leaves the collection and its deletion
is cancelled. The app hides a saved title from everyone straight away, without
waiting for that run.

**Ignore does not change Maintainerr.** An ignored title is still deleted on
schedule. It only stops being shown to you.

The next card appears without waiting for a Save or Ignore to be written. If
the write fails, a notice names the title and the card comes back next.

Every Save and Ignore gets an Undo bar. **My picks** lists your saves and
ignores that are still in Leaving Soon, and each one can be undone there. A save
drops off that list once Maintainerr's rule run takes the title out of the
collection. After that, remove it from the Saved playlist in Jellyfin instead.

## Where the data comes from

Nothing is stored in the app, and it has no database or PVC.

- **Queue:** every active Maintainerr collection whose title starts with
  `Leaving Soon` and that deletes something. That is "Leaving Soon - Movies" and
  "Leaving Soon - TV". The DO_NOTHING "TV seasons (preview)" group is skipped.
  Items come from `GET /api/collections/media/<id>/content/<page>` and are
  ordered by deletion date: `addDate` + the collection's `deleteAfterDays`.
- **Hidden:** any title in anyone's Saved playlist (every enabled Jellyfin user
  is read), plus the titles in your own Ignored playlist.
- **Cards:** Jellyfin item details for you (overview, genres, rating, watched
  state). The poster, backdrop and logo are proxied through `/img/<id>/<type>`,
  so the admin key never reaches the browser.
  The browser loads the details and images of the next 4 cards behind the one
  on screen, so the next card is usually ready when you swipe.
- **Writes:** a Save or Ignore reads the whole playlist, so it takes seconds on
  a long one. Each playlist has one queue; whatever piled up while Jellyfin was
  busy goes in one call. Each write is answered for its own title, once the
  playlist has been read back; if Jellyfin times out, the whole call fails. The
  review queue and My picks wait for every write already received, so a reload
  mid-swipe does not offer the same titles again. After 90 seconds they give an
  error instead of a stale list. Waiting writes are in memory: do not restart the
  pod while someone is swiping.
- **Caches:** the Maintainerr list and the user list are cached for 5 minutes.
  Saved and Ignored playlists are cached for 1 minute, and your own are
  dropped as soon as you act.

A series added to a Jellyfin 12 playlist is stored as all of its episodes.
Ignoring or saving a 278-episode show therefore adds 278 entries. The app
matches entries by `SeriesId`, and removes them in batches of 40 when you undo.

## Who is signed in

authentik's proxy outpost sits on the route (`authenticated-user` middleware)
and sets `X-authentik-email` / `X-authentik-username`. The app maps the caller
to a Jellyfin account in this order:

1. The SSO-Auth plugin's `CanonicalLinks` on the `authentik` provider. These
   are keyed by the authentik `sub`, which is the email (`subMode: user_email`).
   See [jellyfin-sso.md](jellyfin-sso.md#accounts).
2. Otherwise, a Jellyfin user whose name matches the authentik username,
   ignoring case. This is the same rule the plugin uses to adopt accounts.

Anyone with no match gets a "No Jellyfin account" page and cannot change
anything. To let them in, link their account in Jellyfin (`/SSOViews/linking`,
or a first SSO login) or create a matching Jellyfin user.

The app trusts those headers completely and acts with an admin key. That is
safe only because `ciliumnetworkpolicy.yaml` admits Traefik alone, and every
request through Traefik carries headers the outpost has overwritten.
`/healthz` is the one path routed around authentik (`local-api`), for Gatus.

## Operating it

- The nightly downscaler scales it to 0 from 01:00 to 07:00. The Gatus check
  has a matching maintenance window.
- A start takes about 30 s, because `dotnet run` compiles `App.cs`.
- **Icon:** `resources/icon.svg` (an hourglass with a green "keep" heart) and a
  square 180 px `apple-touch-icon.png`, stored as `.png.b64` because Flux's
  source-controller drops `*.png` from its artifact. The app serves both at
  `/icon.svg` and `/apple-touch-icon.png`, outside authentik. The
  ApplicationDefinition's icon points at the first one. The setup guide keeps
  its own copy in `public/logos/leaving-soon.svg` for its tile and Holm's.
- The setup guide (Forgejo `docs/setup`) has a Leaving Soon page and Holm tile,
  and setup-status lists it in `AUTHENTIK_APPS` for the "My apps" status.
- Settings are env vars in `helmrelease.yaml`: `COLLECTION_PREFIX`,
  `IGNORED_PLAYLIST_NAME`, `SAVED_PLAYLIST_NAME`, `JELLYFIN_URL` and `MAINTAINERR_URL`.
  `JELLYFIN_API_KEY` comes from OpenBao `clusters/equestria/apps/jellyfin/api-key`.
- To run it locally against the live APIs (from a host that resolves
  `*.svc.cluster.local`): export `JELLYFIN_API_KEY`,
  `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` and
  `ASPNETCORE_URLS=http://127.0.0.1:18080`, then run `dotnet run App.cs`. Pass
  `-H X-authentik-email:<email>` to act as someone, and remember that writes
  land in real Jellyfin accounts.
