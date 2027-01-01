# IPTV / Live TV

How the live-TV lineup is put together, what keeps it healthy, and how to fix
it when the guide goes blank, a channel goes dead or a logo disappears. Written
after the 2026-09-24 clean-up, when all three had happened at once. Updated
2026-09-26 with the free stream sources and a guide-coverage pass.

## What is where

| Piece | Where | What it does |
| --- | --- | --- |
| Dispatcharr | [`kubernetes/apps/equestria/pvr/dispatcharr/`](../../kubernetes/apps/equestria/pvr/dispatcharr/) — `dispatcharr.<root domain>` | The source of truth: M3U accounts, EPG sources, channels, logos, channel profiles. Serves the M3U/XMLTV/HDHR that Jellyfin reads. |
| ECM (Enhanced Channel Manager) | [`kubernetes/apps/equestria/pvr/ecm/`](../../kubernetes/apps/equestria/pvr/ecm/) — `ecm.<root domain>` | Curation UI and automation on top of Dispatcharr. Its MCP sidecar is the `ecm` server in `toolport-media`. |
| Teamarr | [`kubernetes/apps/equestria/pvr/teamarr/`](../../kubernetes/apps/equestria/pvr/teamarr/) — `teamarr.<root domain>` | Sports: builds per-game event channels (1000+) and per-team channels (409-422) in Dispatcharr, plus their XMLTV. Its MCP is `toolhive-teamarr_*`. |
| game-thumbs | [`kubernetes/apps/equestria/pvr/game-thumbs/`](../../kubernetes/apps/equestria/pvr/game-thumbs/) — `dispatcharr-thumbs.<root domain>` | Renders matchup/team logos. Teamarr's `epg.art_base_url` points here. |
| xcproxy | [`kubernetes/apps/equestria/pvr/xcproxy/`](../../kubernetes/apps/equestria/pvr/xcproxy/) | The VOD proxy: an Xtream Codes API for TiviMate over vodlib's catalog (see *VOD (vodlib and xcproxy)* below). Also serves static M3Us from [`playlists.sops.yaml`](../../kubernetes/apps/equestria/pvr/xcproxy/playlists.sops.yaml) at `/playlists/<key>`, one file per Secret key. Dispatcharr's USNewsON account reads `http://xcproxy.equestria.svc.cluster.local:8080/playlists/usnewson.m3u`. |
| vodlib | [`kubernetes/apps/equestria/pvr/vodlib/`](../../kubernetes/apps/equestria/pvr/vodlib/) | The VOD catalog: reads the provider's VOD lists, matches them on TMDb, writes them as a `.strm` + `.nfo` library on the `vod-library` volume (`/media/vod`) for Jellyfin and Silo, and publishes the catalog xcproxy serves (see *VOD (vodlib and xcproxy)* below). Replaces the Jellyfin Xtream Library plugin. |
| Tunarr | [`kubernetes/apps/equestria/pvr/tunarr/`](../../kubernetes/apps/equestria/pvr/tunarr/) — `tunarr.<root domain>` | TV-style channels scheduled from the Jellyfin library, on channels 2200-2299 (see *Tunarr* below). |
| UHF Server | [`kubernetes/apps/equestria/pvr/uhf/`](../../kubernetes/apps/equestria/pvr/uhf/) — `uhf.<root domain>` | The recording (DVR) server for the UHF player apps (see *UHF Server* below). |
| Teamarr MCP | [`kubernetes/apps/agents/agent-tools-servers/teamarr.yaml`](../../kubernetes/apps/agents/agent-tools-servers/teamarr.yaml) | `ghcr.io/lukeeexd/teamarr-mcp`; writes allowed, destructive tools off. |

`equestria` is shed nightly 01:00-07:00 local
([power states](../cluster-consolidation/24-power-states.md)); ECM and its MCP
are unreachable then. Dispatcharr,
Teamarr, Tunarr, UHF Server, game-thumbs, xcproxy and vodlib are excluded from the shed and stay up.

## Inputs

**M3U accounts:** one main provider carries almost all live streams, with a
backup provider and a VOD account alongside it. A few older accounts are
disabled or in an error state and unused.

**USNewsON** (MSNOW, CNN, Fox News) has no connection limit, so its stream is
the **primary** on channels 1, 10 and 12. The playlist lives in xcproxy (above).
Its upstream refuses any request without `Referer: https://usnewson.com/`
(403), and Dispatcharr only ever sends a User-Agent. Those three channels
therefore use stream profile 8, **ffmpeg (USNewsON Referer)**: the stock ffmpeg
profile plus `-referer https://usnewson.com/`, which ffmpeg's HLS demuxer also
sends on segment requests. Set it on the channel **and** on the USNewsON
streams. Channel playback uses the channel's profile (Dispatcharr ignores a
per-stream profile there), and failover to the provider's backup streams uses
it too. The UI's direct stream preview uses the stream's profile. The
`#referer=…&origin=…` fragment still on the playlist URLs is harmless to
ffmpeg. The **Wrapper** profile (dispatchwrapparr, `/data/dispatchwrapparr/` on
the PVC) also plays them by turning that fragment into headers, but Dispatcharr
then records no codec, resolution or bitrate, so it is not used. The upstream
hosts (`sN.usnlive.com`) rotate. On 2026-09-24 `s5`
(MSNBC) and `s6` (Fox News) were down while `s15` served all three, so the
playlist carries `s15` alternates. Edit `playlists.sops.yaml` with `sops`; the
pod picks up the change without a restart.

**Free sources** (added 2026-09-25), all `max_streams: 0` (no connection limit):

| Account | Playlist | Refresh |
| --- | --- | --- |
| iptv-org Canada / United States / United Kingdom | `https://iptv-org.github.io/iptv/countries/{ca,us,uk}.m3u` | 24 h |
| Pluto TV United States / Canada | [BuddyChewChew/pluto](https://github.com/BuddyChewChew/pluto) `pluto_us.m3u` / `pluto_ca.m3u` | **6 h** |

They add about 2,700 streams and no channels (auto channel sync is off on every
group). Where one carries exactly what a lineup channel carries, its stream is
first on that channel; see *Free streams first*. Pluto needs the short refresh.
Every Pluto URL carries a session JWT that expires 24 h after it was minted, and
the upstream repo regenerates the playlists every 5-7 h. The URL changing on
every refresh is safe: Dispatcharr's `m3u_hash_key` is `tvg_id,m3u_id,name`, so
a refresh rewrites each stream's URL in place and its stream id, and every
channel link to it, stays. Pluto's Canada streams play from equestria's US
egress.

**EPG sources** — what actually feeds the guide:

| Source | Feeds |
| --- | --- |
| The main provider's own EPG | Its streams, matching its `*.us` tvg-ids. **Refreshes every 6 h**: the file reaches only ~28 h ahead, so at 24 h the guide on ~90 channels ran out around 12:00 UTC every day (fixed 2026-09-26). |
| A secondary national EPG | Most national cable/premium rows, including the `*west.us` rows. **It is a trial feed — if it stops refreshing, most cable/premium channels lose their guide.** |
| Teamarr's XMLTV endpoint | Event + team channels. Teamarr's `dispatcharr.epg_id` must point at **this** source. |
| A West-supplement EPG | The West guides the secondary EPG lacks: `Syfy.HD.(Pacific).us2`, `TNT.HD.(Pacific).us2`, `USA.Network.HD.(Pacific).us2` (added 2026-09-24) |
| Gracenote US Locals | Local stations, keyed by **Gracenote station id** (`21103`, `43730`...) |
| Gracenote US | National channels |
| Gracenote Canada | Canadian channels |
| Gracenote UK | Unused |
| Gracenote Ireland | Unused |
| iptv-epg.org Canada / UK / US (`https://iptv-epg.org/files/epg-{ca,gb,us}.xml.gz`) | Unused (added 2026-09-25). Loaded as a fallback; the free playlists' tvg-ids (`Name.us@SD`) mostly don't match its ids. |
| Pluto TV ([i.mjh.nz](https://github.com/matthuisman/i.mjh.nz) `PlutoTV/all.xml.gz`) | Unused (added 2026-09-25), 6 h refresh. For the 24/7 news channels Pluto streams, its guide is only the channel name every 15 minutes. |
| Twitch | Channel 9000 |

The gracenote sources come from a public EPG aggregator that moved hosts and
renamed every file in 2026-09; the old URLs stopped serving guides while
Dispatcharr kept reporting them as `success` (the sources still carry the old
host's name in Dispatcharr). All of them are on the gracenote flavour now. The
aggregator publishes each guide in a gracenote flavour (channel id = Gracenote
station id) and an iptv flavour (channel id = `name.cc`), plus 14- and 3-day
variants and per-market files. **The flavour decides which tvg-ids match** — a
channel linked to `21103` needs a gracenote file.

## Channel map

| Numbers | Group | What |
| --- | --- | --- |
| 1-22 | United States | News + a few nationals |
| 63-94 | United States | Locals: Raleigh, Wilmington, Greensboro, Minneapolis, Denver, LA, Seattle |
| 103-118 | Canada | Edmonton/Alberta: CTV Comedy (103), locals, CTV2 Alberta, OMNI Prairies, CityNews Alberta, CBC News Edmonton |
| 120-128 | Canada | Toronto/Ontario: OMNI 1/2, CHCH, TVO, YES TV, CP24, CityNews and CBC News Toronto (the big-four Toronto locals stay at 108-113) |
| 130-137 | Canada | National news: CBC News Network, CTV News Channel, Global National, CityNews 24/7, CPAC, BNN Bloomberg, Weather Network, APTN |
| 140-199 | Canada | English specialty: CTV/Corus/Rogers entertainment, lifestyle, factual, Crave/HBO/Starz/Super Channel, kids |
| 200-282 | Movies | HBO/Cinemax/Starz/Showtime/MGM+/MoviePlex etc., **East and West as separate channels** |
| 283-305 | Movies | Added 2026-09-24: The Movie Channel + Xtra, IndiePlex E/W, SundanceTV E/W, IFC, HBO Latino, ScreenPix x4, Showtime/SHOxBET/MGM+ **West** feeds, Cinemax Classics, Cinemax Spanish |
| 409-414 | Sports | Teamarr-managed **team** channels (one per team per league) |
| 512-645 | USA Premium | Cable networks; `(West)` variants next to their East channel |
| 1000+ | Sports | Teamarr **event** channels, created and deleted per game |
| 2009-2032 | Sports | Sports networks (ESPN, FS1, TSN, Sportsnet...) |
| 3000+ | 24/7 Streams | Single-show loop channels; no real guide exists for them |
| 9000 | Twitch | Twitch |

## East / West rules

A West channel is the East network time-shifted 3 hours. To keep them correct:

1. **Streams:** a `(West)` channel takes only streams whose name says `WEST` /
   `(West)`; an East channel never does. Provider naming families that have
   been reliable: `US: <NAME>` (East) and `US: <NAME> WEST` (West), with
   `US <Name> (East) (H)` as a backup.
2. **Guide:** a West channel links to the `<name>west.us` row, never to the
   East row. `ecm_audit_epg_duplicates` lists every set of channels sharing one
   EPG row — that is the fingerprint of a West channel pointed at the wrong
   guide. Intentional shares: alt feeds (`Aspire (A)`, `PixL (S)`...) and
   East/West pairs that have no West row anywhere (below).
3. **Where West rows live.** The secondary national EPG has `<name>west.us` for
   most networks. For the rest, look in **the gracenote US file**: its
   `(Pacific)` rows are keyed by Gracenote station id (VH1 HD (Pacific) is
   `64634`, HBO Movies HD (Pacific) is `59847`, the Showtime family's `*HD
   (Pacific)` rows...). The West-supplement EPG supplies USA/TNT/SYFY West
   (`*.HD.(Pacific).us2`). To search gracenote US, grep the display names;
   don't parse it. It is served **uncompressed, several GB, despite the `.gz`
   name**:

   ```bash
   curl -so gn.xml "<gracenote US source URL from Dispatcharr>"
   LC_ALL=C grep -A3 -iE '<display-name>VH1[^<]*</display-name>' gn.xml
   ```

   Gracenote also tracks **renames**: HBO Family is now *HBO Movies*, Starz
   Kids & Family is *Starz Kids*, 5StarMAX is *Cinemax Classics*, MAX Latino is
   *Cinemax Spanish*, and Showtime's main channel is *Paramount+ with Showtime*.
   ThrillerMAX, OuterMAX and MovieMAX no longer exist.
4. **Some West feeds were dropped upstream.** No source (the secondary EPG, the
   West supplement, gracenote, the provider's own EPG) has a West schedule for
   Starz in Black or the Starz multiplex channels (Cinema, Comedy, Edge, Encore
   Action / Black / Classic / Family / Suspense). The secondary EPG marks their
   `*west.us` rows "Channel No Longer Available". Their `... WEST` streams still
   played, but with no West guide they were just duplicates of East, so
   channels 256, 258, 260, 266, 268, 270, 272, 274 and 278 were **deleted on
   2026-09-24**, along with 280 Starz Kids & Family West (dead stream, network
   renamed). Don't re-add them unless a real West schedule appears.
5. **Check it with `scripts/iptv-audit.py`**, not by eye. It pairs each West
   channel with its East partner and reports any whose guide is not the East
   guide shifted +3h (matched on identically titled programmes that line up to
   the minute). Rerun-heavy channels would match anything on titles alone.
   **Live sports read as +0h.** Both feeds air a live game at the same moment.
   On 2026-09-26 TNT (West) was flagged that way over a weekend of NHL, college
   football and AEW, while its non-live programmes were correctly +3h. Compare
   the non-live rows before relinking a flagged West channel.

## What went wrong in 2026-09 (so it is recognisable next time)

- **Dead channels, especially West and movie channels.** The provider
  re-numbered its streams and dozens of channels were left with zero streams.
  ECM's `match_streams_to_channels` found nothing even at score 0.3, so they
  were re-attached by hand from `bulk_search_streams`.
- **Blank guide on locals.** The EPG aggregator's old URLs stopped serving
  guides (the files moved and were renamed), but Dispatcharr still reports the
  sources as `success` — nothing alerted.
- **Blank guide on cable/premium.** Channels were linked to EPG rows from those
  dead sources, or to rows Dispatcharr never loaded programmes for.
  **Dispatcharr only stores programmes for rows linked to a channel at refresh
  time** — after re-linking, refresh the source or the channel stays blank.
- **West channels linked to the wrong guide** (USA/TV Land/Oxygen West on `nickelodeonwest.us`,
  TNT/VH1 West on `animalplanetwest.us`...), and East channels carrying
  `*west.us` ids (TBS, Bravo, Food, Disney...).
- **Team channels without logos.** 409-421 were hand-made Dispatcharr channels
  with no logo and no owner. They were converted to Teamarr-managed teams
  (template 2, `team_channel_logo_url` → game-thumbs) so Teamarr sets and keeps
  the logo. By the late review only a few of them were still in Teamarr; see
  *State after the 2026-09-24 changes*.
- **Teamarr `dispatcharr.epg_id` pointed at the provider's EPG** instead of
  Teamarr's own, so every generation refreshed the full provider guide and
  looked for its own `teamarr-*` rows there. `cleanup_unused_logos` was off,
  leaving hundreds of per-game logos behind.

## Connection budget (why "West doesn't work")

**The main provider allows `max_streams: 2`, and nearly every premium, movie
and West channel has only that provider's streams.** A third tune fails with
`No stream available for channel ...: All active M3U profiles have reached
maximum connection limits` in the Dispatcharr log and a `503` to the client,
which Jellyfin shows as a channel that will not play. Dispatcharr also keeps a
channel's upstream open for a while after the last client leaves. So hopping
East -> West -> another movie channel can use up both slots with nothing
actually being watched.

On 2026-09-24 a sequential probe of the movie/West channels failed about half
of them with `503`. VH1 West, one of the "dead" ones, played fine after a 60 s
pause. **A channel that 503s is not dead until it fails with nothing else
playing.** `scripts/iptv-audit.py` deliberately does not probe streams for this
reason.

Levers, cheapest first:

- **2 is the plan's real limit** (confirmed 2026-09-24), so `max_streams: 2` on
  the main provider's M3U account is correct. Don't raise it: the provider
  would refuse the third connection instead of Dispatcharr.
- **The backup provider as backup.** It carries a few dozen East/national
  channels and **no West feeds**. On 2026-09-24 its stream was appended as the
  last stream on every lineup channel it carries (including FX/FXX/FXM, Starz
  East, USA, LMN, IFC, TSN 1-5, the LA and NY locals). When both main-provider
  slots are busy, those East channels fail over to the backup instead of
  failing. That leaves the main provider's slots for the West and premium
  channels only it has. When adding a channel the backup carries, add its
  backup stream last.
- **Free streams first.** Eleven channels now start on a verified free stream
  with no connection limit, so watching them uses no main-provider slot unless
  the free stream fails over. See *Free streams first*.
- Dispatcharr's channel shutdown delay (Settings -> Proxy,
  `channel_shutdown_delay`) is already `0` (checked 2026-09-26).

**Stream order on a channel** (failover goes down the list):

1. Unlimited sources: USNewsON, and free streams verified as the same channel
   (see *Free streams first*).
2. Main-provider feeds of that exact network and feed. Existing, proven streams
   come first, then `US: <NAME>`, `(H)`, `USA`, `(S)`/`(A)`, and the
   `(US) (X2)`/`(US) (CX)` families.
3. Prime/Tubi FAST versions. On locals these are usually news-only loops, not
   the station's broadcast, so they are a last resort.
4. The backup provider, highest resolution first.

## State after the 2026-09-24 changes

Applied through the ECM and Teamarr MCPs (`toolhive-ecm_*`, `toolhive-teamarr_*`):

| Area | State |
| --- | --- |
| Backup-provider streams | Backup stream appended to every lineup channel the backup provider carries. See *Connection budget*. |
| Teamarr | `epg.cron_expression` moved from `0 6,18 * * *` (06:00 was inside the shed, so it never ran) to **`0 10,18 * * *`**. The Racing template now has `event_channel_logo_url: {league_code}/leaguelogo.png` and `program_art_url: {league_code}/leaguethumb.png`. game-thumbs serves real league marks there and answers `400` for an unknown league. |
| Team channels | Teamarr owns 409 Hurricanes, 410 Panthers, 411 Hornets, 412 Oilers, 413 Elks and 414 Oil Kings, all with logos. **The Tar Heels were dropped on purpose** (David removed them from Teamarr overnight). The morning re-add of them was a misunderstanding and has been undone: those teams were deleted (Teamarr removed channels 416-422 with them), and the orphan channel at 415 was deleted. Don't bring 415-422 back. |
| Dead guides re-linked (gracenote US) | 643 VH1 West → VH1 HD (Pacific) `64634`, now a real West guide. 222/223 HBO Family E/W → HBO Movies `59845`/`59847`. 279 Starz Kids & Family (East) → `19635`. 623 Smithsonian → Smithsonian HD Network `58532`. The eight Starz multiplex West channels → their national HD rows (see *East / West rules* 4). |
| East/West pairs moved to gracenote US | So each pair's two feeds come from one source and line up at +3h: FX 210/563 → `58574`, FX West 211 → `59814`; HBO Drama 228/229 → `59363`/`59366`; HBO Hits 230/231 → `59368`/`59355` (229-231 had **no link at all**); MoreMAX 237/238 → Cinemax Hits `59373`/`59375` (238 had been linked to an empty provider row). |
| USA West fixed again | 641 had drifted onto a same-named row in the provider EPG (which copies the East schedule) instead of the West supplement's. Now linked by row id to the West-supplement source. See Traps. |
| Starz West | Removed 2026-09-24: 256, 258, 260, 266, 268, 270, 272, 274, 278 (no West schedule anywhere) and 280 (dead stream). See *East / West rules* 4. No West channel now sits on a national guide on purpose; `KNOWN_NO_WEST_GUIDE` in `scripts/iptv-audit.py` is empty and is where one would go. |
| Movies | Channels added at 283-305 (see *Channel map*). Every primary stream was probed OK one at a time before creation. Each has a logo from the guide row, a primary + backup stream where the provider has one, and a guide row from one of the EPG sources above. |
| New-channel gotcha | `ecm_create_channel` puts a new channel in **every** channel profile, including Locals. Movie channels don't belong in Locals, so the new ones were removed from it with `ecm_apply_profile_to_channels(profile_id=<Locals>, enabled=false)`. Do the same for any channel you add. |
| Last guide gaps closed | 103 was named *Comedy Central* but carried **CBS Denver/Greensboro streams**. It is now *CTV Comedy*, with its own CTV Comedy streams, the gracenote Canada row `76863` and its logo. 111 CTV2 Toronto had been linked to CHWI (the Windsor/London CTV2) and is now on *CTV Two - Toronto HD* `72705`. 209 FilmRise Western: no guide source has a `filmrisewestern` id, but the provider EPG has an `US FilmRise Western (S)` row, so that stream is now primary and the channel is linked to that row. 546 CW (Philly) and 2013 ESPN 3 were deleted (no guide exists for either). |
| Renames | 222/223 → *HBO Movies (East/West)*, 279 → *Starz Kids*, matching the networks' current names. |
| Audit | `scripts/iptv-audit.py` is clean: every channel outside 24/7 has a guide and a resolving logo, and every West channel with an East partner is at +3h. |
| Stream review (evening) | Every United States + Movies channel (148) was matched against all ~25k Dispatcharr streams by normalised name, East/West kept apart, with call signs for the locals. 369 missing duplicates were added to 107 channels and each list was reordered per *Stream order on a channel*. 12 streams were removed: MSNBC and a dangling deleted-stream reference on 12 Fox News, CNN International on 10 CNN (moved to 11), a West feed on 224 HBO Signature (East), and a college-football event stream on 67 WRAL. 68/69 WWAY had both held the same mix of ABC and CBS streams; they are now split, ABC-named feeds on 68 and CBS-named ones (incl. `WWAY DT2`) on 69. Renamed multiplex channels carry both names' feeds: ActionMAX + *Cinemax Action*, MoreMAX + *Cinemax Hits*, 5StarMAX + *Cinemax Classics*, HBO Family + *HBO Movies*, BBC World News + *BBC News*. The locals were already complete: every call-sign match was attached. |

## Canada rebuild (2026-09-24, later)

The Canada group was rebuilt from 12 channels to 84: Edmonton + Alberta-wide,
Toronto + Ontario-wide, national news, and English specialty. French and
Calgary/Ottawa/London locals are out of scope on purpose. Station lists came
from [Wikipedia's list of Canadian TV stations](https://en.wikipedia.org/wiki/List_of_television_stations_in_Canada).

- **Streams:** every channel's candidate streams were probed one at a time. Each
  channel has at most 4, with the probe-verified ones first; streams that failed
  a probe were dropped. Only the main provider carries Canadian streams (the
  backup has TSN and nothing else), so no Canada channel has a backup stream.
  Naming families that probed well: `CA <Name> (FL)`, `CA <Name> (D)` and
  `(CA) (PRIME|CITY|GLB) <Name> (FHD)`.
- **Fixed on the old 103-114:**
  - 109 Citytv Toronto carried a *CityNews Toronto* stream (the 24/7 news
    loop, not CITY-DT).
  - 105/112 Global News Edmonton/Toronto were both linked to Global **BC1**'s
    guide.
  - 103's guide link had gone.
  - 111 still pointed at CHWI (Windsor).
  - 107 and 109 had `[Unk]` names.
- **CTV2 Toronto *is* CKVR Barrie.** Gracenote's *CTV Two - Toronto* row is
  CKVR, so 111 carries both the `CTV2 TORONTO` and `CTV2 Barrie` streams. Don't
  add a separate Barrie channel.
- **Guides:**
  - Most channels use Gracenote Canada station ids, linked by `epg_data_id` to
    rows in source 1 (see Traps).
  - HGTV Canada, T+E, Discovery Science, Animal Planet and HBO Canada 2 have no
    Gracenote Canada row and use mybunny's `*.ca` rows.
  - **No guide exists** for the 24/7 news loops: 105 Global News Edmonton, 112
    Global News Toronto, 118 CBC News Edmonton, 128 CBC News Toronto and 132
    Global News National. mybunny maps them onto the over-the-air stations'
    guides, which is the wrong schedule. They are deliberately left unlinked, so
    Dispatcharr gives them its placeholder programmes (titled with the channel
    name). The audit doesn't flag them. Re-checked 2026-09-26: Pluto now
    streams 105, 112, 128 and 132, but its guide rows only repeat the channel
    name. The provider's `CBC News Edmonton Channel` row has no programmes.
    Still no real guide anywhere.
- **Dropped:**
  - OWN Canada (no Canadian guide).
  - ABC Spark (both streams failed their probes).
  - Family Channel (its only guide, mybunny `familychannel.ca`, reads
    "Channel No Longer Available").
  - Yes TV Edmonton (CKES) and OMNI Edmonton (CJEO) as separate feeds (the
    provider has neither; OMNI Prairies is the Alberta OMNI feed).
- **Profiles:** Canada channels are in Plex, UHF and Cable, and not in Locals or
  DebUHF. New channels were set to match.
- **`[Unk]` suffixes:** 156 channel names across all groups ended in `[Unk]`. The
  suffix was stripped by a name-only bulk rename. No current ECM rule, stream
  name or repo file produces it, so it was a leftover from an earlier import.

## Free streams first (2026-09-25)

Every United States and Canada channel was matched against the free sources
(see *Inputs*). A candidate counted only if a frame pulled from it inside the
Dispatcharr pod showed the channel `/output/epg` said was on air at that moment.
Eleven passed, and their free stream now sits first, ahead of the channel's
existing streams, which are unchanged:

| Ch | Channel | Free stream (source) |
| --- | --- | --- |
| 7 | ABC NEWS | ABC News Live (Pluto) |
| 8 | BBC AMERICA | BBC America (iptv-org). MPEG-2 video, so Jellyfin transcodes it. |
| 9 | BBC WORLD NEWS | BBC News (Pluto) |
| 14 | CNBC | CNBC (iptv-org) |
| 20 | SYFY | SYFY East (iptv-org) |
| 105 | Global News Edmonton | Global News Edmonton (Pluto) |
| 112 | Global News Toronto | Global News Toronto (Pluto) |
| 127 | CityNews Toronto | CityNews Toronto (iptv-org, Rogers' own CDN) |
| 128 | CBC News Toronto | CBC News Toronto (Pluto) |
| 132 | Global News National | Global News National (Pluto) |
| 136 | The Weather Network | The Weather Network (Pluto) |

Rejected, and why, so the same candidates aren't re-tried:

- **Local stations' own entries** (iptv-org `ABC KSTP-TV`, `CBS KIRO-TV`,
  `Fox KTTV`...; Pluto `KIRO Seattle`, `FOX LOCAL Los Angeles`, `NBC Los Angeles
  News`) and every `CBS News <city>` are the stations' news-only digital
  streams, not the broadcast. The URLs give it away (`kirobreaking`, Amagi and
  Tubi playout hosts).
- **Labels lie.** iptv-org's "Fox News Channel" is *LiveNOW from Fox*, and its
  "CTV Life Channel" URL is `.../ANIMALPLANETHD/`.
- **Restreams on bare IP addresses** failed or died within minutes (CP24
  answered one probe, then 403'd). MS NOW, Comedy Central, Fox Business, CBS
  East, CTV Toronto, Cottage Life, T+E and CPAC were dead on the day.
- **Geo-blocked:** the CBC local stations (CBXT, CBLT) 403 outside Canada.
- **Right content, wrong presentation:** both sources' *CBC News Network*
  (iptv-org `CBC_News_International`, Pluto *CBC News*) is the live channel
  inside an L-shaped wrapper with a weather sidebar and headline ticker. 130
  kept the provider's full-screen feed first. The same wrapper is the whole
  point of 128 CBC News Toronto, so there it matches.
- **Different feed:** the US History, Nat Geo and C+I feeds for the Canadian
  channels; East-only feeds for 3 Comedy Central (West) and 21 SYFY (West);
  Pluto's own *Comedy Central* and *MTV* channels; CNN Headlines; ABC News
  Live 1-10 (event feeds); APTN Beyond; Super Channel Hearties.

To try another candidate: pull 8-10 s with `ffmpeg -t 8 ... -update 1 x.jpg`
inside the Dispatcharr container (so geo-blocking and reachability match real
playback), look at the frame, and compare it with the channel's current
`/output/epg` programme. Free sources cost no provider connections, so probing
them is safe. Put the stream first with Dispatcharr's API: `PATCH
/api/channels/channels/<id>/ {"streams": [...]}` sets the order exactly. Then
tune the channel through `/proxy/ts/stream/<uuid>`: `/proxy/ts/status` shows
which stream served it.

## Guide pass (2026-09-26)

| Change | Why |
| --- | --- |
| Main-provider EPG refresh 24 h → **6 h** | ~90 channels had only 9-10 h of guide ahead. See *Traps*. |
| 214 FXM → gracenote US FXM `14988` | It had no guide link at all. |
| 644 Viceland → gracenote US *Vice HD* `65732` | It was on mybunny's `vicelandstatic.us`, which is "Viceland Programming" all day. |

After it, every channel outside 24/7 Streams except the five news channels
above has a real guide reaching at least 20 h ahead. The one exception is 635
TV Land (West), via mybunny, at about 19.5 h.

## Plan (open work)

`[UI]` means ECM's MCP cannot do it (see Traps).

1. **Close the audit's blind spots.** `scripts/iptv-audit.py` counts
   Dispatcharr's placeholder programmes as a guide, so an unlinked channel
   passes. It also doesn't check how far ahead a guide reaches, which is how the
   2026-09 part-day blanks went unnoticed. It should flag channels with no
   `epg_data_id` (outside the five known news channels) and guides reaching
   less than ~20 h ahead.
2. **Guardrails.** Rename the gracenote sources off the aggregator's old host
   name and the secondary national EPG off "trial" `[UI]`. Move ECM's 03:00
   probe to after 09:00. Run `scripts/iptv-audit.py` after every change and
   whenever the guide looks off.

## VOD (vodlib and xcproxy)

Two apps, one catalog:

- **vodlib** reads the provider's VOD lists, matches them on TMDb, and
  publishes the result twice: as a `.strm` + `.nfo` library on the
  `vod-library` volume for Jellyfin and Silo, and as catalog tables in its
  `vodlib` database. It is the source of truth: all parsing, matching and
  review lives in its App.cs.
- **xcproxy** answers `player_api.php` like an Xtream panel for TiviMate,
  from vodlib's catalog tables (read again every `CACHE_TTL`, 1 h, with
  vodlib's database credentials). It serves the best variant of each title,
  redirects a stream request to the provider URL, and has no TMDb key, no
  database and no list parsing of its own.

```mermaid
flowchart LR
  M3U[provider VOD lists] --> V[vodlib]
  TMDb --> V
  V -->|.strm + .nfo| VOL[(vod-library volume)]
  VOL --> J[Jellyfin]
  VOL --> S[Silo]
  V -->|vod_catalog_*| PG[(vodlib database)]
  PG --> X[xcproxy] --> T[TiviMate]
```

### Matching (vodlib)

vodlib reads `MOVIE_M3U_URL` and `SERIES_M3U_URL` (or one combined `M3U_URL`)
from `clusters/equestria/apps/xcproxy/credentials`. The provider has no Xtream
API of its own and no `.nfo` files next to the MP4s, so the lists are the only
input. What they carry (checked 2026-12-21, ~81k entries):

| Attribute | Movies | Series |
| --- | --- | --- |
| `tvg-type` | `movie` (always present, trusted) | `series` |
| `tvg-id` | IMDb `tt…` (~94%) | TMDb TV id (~94%) |
| `group-title` | `Movie VOD` | the show name; `TV VOD` is a catch-all with no ids |
| title | `Name (Year) 1080p … -GRP [tags]` | `Show S01E02 Name 1080p …`, or a date for talk shows |

How App.cs uses them: classification by `tvg-type`; movies looked up on TMDb by
IMDb id, series by TMDb id; untagged `TV VOD` episodes borrow the id of a
tagged group with the same name, else TMDb search by name (and year), retried
without a country marker (`Riverdale US`), with the year put back into the name
(`Sealab 2021`), with the year ±1 and with `&` and apostrophes put back
(`Ant and Decs` → `Ant & Dec's`; movies too, exact matches only); a provider TMDb id that TMDb does not know
falls back to an exact-name search; a `Title (Year)` with no episode number in
`TV VOD` is a movie and is moved there. Variants of one movie or episode are
ranked by `PREF_QUALITY`, then `PREF_SOURCE`. Series that TMDb resolves to the same show are
merged into one (the provider-tagged one keeps its id; the others' ids stay as
aliases, so old TiviMate favourites still open), and names still shared get ` (year)`, or ` (year, country)`. Dated
talk-show episodes take TMDb's season/episode by air date, ±1 day (a neighbour
whose TMDb name contains the file's guest wins); a dated file for an episode
that also has a numbered file is dropped. TMDb misses are cached for a day but
stamped with the matching-logic version (`MatchLogic` in vodlib's App.cs): bump it when
search changes, and the next pass retries every older miss. IMDb movie ids that
TMDb files as a TV show or episode (award shows, specials) are served from that
record, with no TMDb id. The missing ids are almost all
the LAMA and WORLD release groups and the `TV VOD` group. TMDb answers are
cached in the `tmdb_cache` table (FusionCache's distributed layer, logged so a
failover keeps it).

**Not served:** low-quality releases (CAM/TS/TC/screener named in the release
name itself), episodes with no episode number (season packs, specials), and
titles TMDb has no match for. ⚠️ The provider's `[CAM]`/`[TS]`/`[TC]` bracket tags
are noise: they come from a substring match on the title (`Court Cam`, `Suits`,
`Deadliest Catch`) and are ignored.

**Review queue:** everything not served for the last two reasons is written to
`vod_unmatched` in the `vodlib` database after each pass (every
`SYNC_INTERVAL`, 4 h). Query it through `toolport-postgres`.

```sql
select kind, reason, title, year, series_name, files, first_seen
  from vod_unmatched
 where resolved_at is null and not ignored
 order by kind, reason, title;
```

To act on a row, write only the reviewer columns. The next pass applies them
(`POST /sync` on vodlib starts one now), to both the library and xcproxy:

```sql
update vod_unmatched set override_tmdb_id = 1400, note = 'Seinfeld'
 where kind = 'series' and match_key = 'name:seinfeld:';  -- TMDb TV id for series, movie id for movies
update vod_unmatched set ignored = true, note = 'snooker, not wanted'
 where kind = 'episode' and match_key = '<provider file id>';
```

A row gets `resolved_at` once its title matches (or leaves the lists), and is
deleted 30 days later unless it carries a decision. `GET /stats` and
`GET /unmatched` on vodlib show the same numbers without the database.

### The library (vodlib)

`.strm` + `.nfo` files on the `vod-library` volume (Longhorn RWX,
[`shared/volumes/vod-library.yaml`](../../kubernetes/apps/equestria/shared/volumes/vod-library.yaml)),
mounted at `/media/vod` read-write in vodlib and read-only in Jellyfin,
Silo and Dispatcharr (for *Telecastarr*). Plex is left out: it does not play `.strm` files. No Jellyfin or
Dispatcharr plugin is involved. A **movie or episode gets one file**: its best
variant (`PREF_QUALITY`, then `PREF_SOURCE`) whose stream is not confirmed
dead. The quality label is always in the name:

```
/media/vod/movies/Title (Year) [tmdbid-603]/Title (Year) [tmdbid-603] - 1080p.strm + .nfo
/media/vod/series/Show (Year) [tmdbid-1396]/tvshow.nfo
/media/vod/series/Show (Year) [tmdbid-1396]/Season 01/Show (Year) S01E01 - 1080p.strm + .nfo
```

A release with no resolution in its name is `SD`. A `.strm` holds the
provider's own URL, so Jellyfin plays straight from the provider and nothing
plays through vodlib. ⚠️ That URL carries the provider credentials: so do the
files, `vod_file`, `vod_change` and the catalog tables. Why one file per
title: Jellyfin groups `- <label>` files into versions, but stores every
version after the first as a plain file (`IsShortcut` false, no
`ShortcutPath`), so playing one hands ffmpeg the `.strm` text itself ("Invalid
data found when processing input"; 3,997 movies on 2026-12-22). Episodes
with two qualities (~930) showed up twice instead. The kept file is the one
Jellyfin already had as the primary version (always the best quality), so
items kept their ids. A title whose best stream is confirmed dead
(see *Gone titles*) is written from its next variant; the dead one is asked
about again once its `vod_stream_check` row expires (30 days). Each file has an
`.nfo`, with TMDb's title, plot, cast, ratings, artwork URLs and
`uniqueid type="tmdb"`, so Jellyfin matches each item exactly.

**A pass** (every `SYNC_INTERVAL`, 4 h, and `STARTUP_DELAY` after start):
reload the lists, fill the TMDb cache, resolve episode numbers, plan the
files, check their streams, publish the catalog, write what changed, delete what is gone, record it all
in Postgres, then ask Jellyfin to scan the changed folders
(`POST /Library/Media/Updated`). `GET /status` shows the last pass. vodlib runs
no pass without its database. It is excluded from the nightly shed
(`downscaler/exclude`), so passes run, and failed plays are acted on, overnight
too.

**Tables** (the `vodlib` database, `toolport-postgres`):

| Table | One row per |
| --- | --- |
| `vod_catalog_movie`, `vod_catalog_series`, `vod_catalog_series_alias`, `vod_catalog_episode` | what xcproxy serves, replaced whole each pass: the best variant, TMDb's record as JSON, episodes in final numbering |
| `vod_catalog_state` | when the catalog was last published, and by which run |
| `vod_item` | movie or series in the library: folder, TMDb id, `status` (active, pending, failed or removed) |
| `vod_file` | file written: sha256 of its content and, for a `.strm`, the URL |
| `vod_sync_run` | pass: written/unchanged/deleted, deletes held back, error |
| `vod_change` | file a pass created, updated or deleted, with the old and new `.strm` URL |
| `vod_stream_check` | `.strm` URL (by sha256): last answer (`alive`, `dead`, `unknown`) from a check or a failed play, HTTP status, dead streak, last 404 during playback |
| `vod_provider_pause` | one row: until when the provider asked us to send nothing (403/429/`Retry-After`), kept across restarts |
| `tmdb_cache` | TMDb answer |
| `vod_unmatched` | title left out, for review |
| `vod_exclude` | movie or show you do not want from VOD (see *Excluding a title*) |
| `vod_tunarr_program` | Remote Stream made in Tunarr: its id there, what was last sent (`sent`) and a hash of it. An empty id: sent, not confirmed |
| `vod_tunarr_playlist` | Tunarr playlist (custom show): its id there, name and member hash |
| `vod_tunarr_collection` | movie's TMDb collection, asked again after about 30 days |
| `vod_tunarr_local` | movie or series: how many Jellyfin held at the last Tunarr sync |

`vod_tunarr_pick`, which chose single titles for Tunarr until 2026-12-31, is no
longer read; the table was left in place.

```sql
-- what the last passes did
select id, started_at, status, written, unchanged, deleted, held_back from vod_sync_run order by id desc limit 10;
-- .strm files whose stream moved (provider re-upload, better variant)
select at, path, item_key from vod_change where change = 'updated' and path like '%.strm' order by id desc limit 50;
-- titles waiting on TMDb, or whose episodes could not be resolved
select kind, status, title, folder from vod_item where status in ('pending', 'failed');
-- how fresh xcproxy's catalog is
select * from vod_catalog_state;
-- streams the provider lists but no longer serves, with their files
select f.path, c.status, c.dead_streak, c.first_dead_at, c.playback_404_at from vod_stream_check c
  join vod_file f on encode(sha256(convert_to(f.strm_url, 'UTF8')), 'hex') = c.url_sha
 where c.state = 'dead' order by c.first_dead_at;
```

**Gone titles.** A title the provider stops listing drops out of the next
pass's plan, and its files (or whole folder) are deleted then, under the
guards below. A title it still lists but no longer serves (the stream answers
404; Adventure Boyz, 2026-12-22) is found **when someone presses play**, and only
then: vodlib does not check the library on its own (off since 2026-12-27, to save
the provider's request allowance for playback).

- Jellyfin probes the URL with ffprobe on every play and logs `<url>: Server
  returned 404 Not Found`. vodlib reads those lines from Loki every minute
  (`LOKI_URL`, `LOKI_SELECTOR`) and marks the URL dead, with `playback_404_at`
  set; retries within an hour count once.
- It then asks the provider once itself: a `HEAD`, following the 302 to the
  stream server by hand (it redirects https to http, which .NET will not follow),
  so no video is downloaded. A second 404 confirms it, and a pass starts right
  away to remove the title (at most one such pass every 15 min). A 200 clears the
  mark. Anything else keeps the mark, and the next failed play an hour or more
  later confirms it.
- Only Jellyfin's plays count. TiviMate plays through xcproxy's redirect and
  Silo is not in `LOKI_SELECTOR`, so their 404s are not seen.

Two optional checks are in the code, both set to `0` (off): `STREAM_SWEEP_BATCH`
(URLs on disk checked every `STREAM_SWEEP_INTERVAL`, 15 min) and
`STREAM_CHECK_PASS_MAX` (new URLs checked in a pass before they are written).

A pass removes a file (or switches it to its next variant) once its stream has
been dead twice in a row: a failed play and the check that confirms it, or two
failed plays at least an hour apart. It leaves the disk, the catalog and, through
`POST /Library/Media/Updated`, Jellyfin. A folder
left with no `.strm` is removed whole. Only 404/410 count as dead: a timeout,
403, 429 or 5xx (a connection limit, a ban, an outage) never removes anything,
and when over half of 100+ fresh checks come back dead they are stored as
unknown. `STREAM_CHECK_CONCURRENCY` (1) caps HEAD requests in flight; do not set it
to `0`, which also stops the removal of titles a play found dead. A removed title
gets another chance after 30 days, when its row expires; if its stream is still
dead, the next failed play removes it again.

⚠️ **If you turn the checks back on, keep them a trickle.** The provider answers
429 above about **40 requests a minute**, and to short bursts (12 checks in 2.2 s), so checks in a
pass are `STREAM_CHECK_PAUSE_MS` (3 s) apart. It also seems to limit the total:
after a few hundred requests it blocks the **whole account** for 24 h (403,
`account temporarily blocked: too many requests`). The sweeper used to run
continuously at 3 s, and did that every night from 2026-12-23 to 12-25 within
an hour of the last block ending (after roughly 370 to 450 checks). While
blocked, no VOD title plays, and Jellyfin cannot read a title's length from the
stream, without which it saves no resume point.

A 403 therefore counts the same as a 429: every request vodlib sends the
provider (stream checks and the pass's list reads) stops for 15 minutes, or for
the `Retry-After` if longer, and the answer is not recorded. Any other answer
carrying a `Retry-After` (a 503) pauses for exactly that. Both header forms
count (seconds or an HTTP date), capped at 24 h. A pause is only extended,
never shortened, and is stored in `vod_provider_pause`, so a restart or rollout
keeps waiting:
`select paused_until at time zone 'America/New_York', status from vod_provider_pause`.

The catalog xcproxy serves is published after the check and leaves the same
dead streams out: a title whose best variant is dead is served from its next
live one, a title with none left is dropped, and so is a series left with no
episodes (the `Catalog without dead streams` log line counts them). A title
no `.strm` is planned for (TMDb not asked yet) is not checked, so stays in.

**Safety.** Only `.strm`/`.nfo` files and item folders under `movies/` and
`series/` are deleted. A title TMDb has not answered for yet keeps last pass's
folder, and so does a show whose episodes failed to resolve. Deletes for a
whole kind are held back, and logged in `held_back`, when they would remove
more than `MAX_DELETE_FRACTION` (25%) of its `.strm` files, or when the lists
had none of it; a kind the lists had none of also keeps its catalog rows.
Deletes caused by `vod_exclude` are not held back and do not count towards that
share.
`DRY_RUN=true` records the would-be changes in `vod_change` and touches no
file (the catalog is still published). A file whose hash matches `vod_file`
costs one stat; a file the database does not know is read back and compared,
so a lost database never rewrites the library.

**Only what changed is written.** A `.strm` is rewritten when its provider URL
changes. An `.nfo` is rewritten only when what Jellyfin identifies the item by
changes (title, year, TMDb/IMDb id, season/episode, air date), not when
TMDb's rating, plot, cast or artwork drift (`identity_sha` in `vod_file`). So
a TMDb cache refresh rewrites nothing. A change to what vodlib puts in an
`.nfo` therefore reaches existing files only through the layout number in the
identity (`MovieNfoLayout` in `App.cs`): bump it and the next pass rewrites
every movie `.nfo` once. Jellyfin is then asked to re-read just
the folders that changed, 200 per request; only above 5,000 (a first fill)
does it get the two roots instead. A file that fails on the NFS share is
retried, then skipped and left for the next pass.

**Excluding a title.** A row in `vod_exclude` takes a whole movie or a whole
show out of VOD: its `.strm`/`.nfo` folder, the catalog xcproxy serves, and
Tunarr. There is no season or episode level. The next pass applies it
(`POST /sync` on vodlib starts one now) and tells Jellyfin about the folders;
xcproxy follows within an hour. The key is the kind (`movie` or `series`) and
the TMDb id, so a title can be excluded before the provider lists it. A movie
TMDb files as a TV show or episode has no movie id and cannot be excluded.
Deleting the row brings the title back on the following pass.

```sql
insert into vod_exclude (kind, tmdb_id, note) values ('movie', 603, 'The Matrix: own the disc');
insert into vod_exclude (kind, tmdb_id, note) values ('series', 1400, 'Seinfeld');
select e.kind, e.tmdb_id, e.note, e.added_at, i.title, i.status
  from vod_exclude e left join vod_item i on i.tmdb_id = e.tmdb_id and i.kind = e.kind
 order by e.added_at desc;                     -- status removed: taken out; no title: never listed
delete from vod_exclude where kind = 'movie' and tmdb_id = 603;
```

The pass report (`GET /status`) counts what was excluded (`MoviesExcluded`,
`SeriesExcluded`).

**Jellyfin library:** one mixed *On-Demand* library on both
`/media/vod/movies` and `/media/vod/series`, with the *Nfo* metadata reader
enabled. It replaces the Xtream Library plugin, which wrote its own tree
from Dispatcharr into an earlier library of the same name. Jellyfin keys a
library by its name, so recreating it under a used name inherits the old
library's items; the per-library refresh did not pick up new paths, the full
*Scan Media Library* task did.

### Serving (xcproxy)

xcproxy reads the catalog at its first request and every `CACHE_TTL` after,
in one repeatable-read snapshot; a failed read keeps serving the last one and
retries a minute later. `GET /stats` shows when vodlib published what it
serves. A merged series answers under its alias ids too
(`vod_catalog_series_alias`). Stream URLs (`/movie/…`, `/series/…`) redirect
to the provider URL in the catalog, so the ids TiviMate holds are vodlib's
stable hashes of the provider's file ids.

**The move from xcproxy-only (2026-12).** xcproxy used to do all of the
matching itself, with a SQLite TMDb cache on its `cache` volume and its own
`xcproxy` database for `vod_unmatched` (no decisions had been recorded). On
its first start after the move, `TmdbCacheSeeder` copies the unexpired SQLite
entries into vodlib's `tmdb_cache` and writes `tmdb_cache.json.seeded` next to
the file; vodlib waits `STARTUP_DELAY` (300 s) before its first pass so the
copy lands first. Until vodlib's first pass publishes the catalog, xcproxy
serves an empty one. Left to remove later: the seeder and the `cache` volume,
and the orphaned `xcproxy` database and role.

## Telecastarr (channels from our own files)

A Dispatcharr plugin that loops media folders as TV-style channels, with guide
data. Its settings live in Dispatcharr's database, not in git. The pod mounts,
in both the `app` and `celery` containers:

| Path | Source | Access |
| --- | --- | --- |
| `/media/movies`, `/media/tv` | `truenas-media` (subPath) | read-only |
| `/media/vod` | `vod-library` (vodlib's `.strm` files) | read-only |
| `/media/dvr` | `truenas-media` (subPath) | read-write: Dispatcharr's DVR records here |

Nothing else on the media share is visible to Dispatcharr.

- **Library folders** is `/media/movies`, `/media/tv`, `/media/vod/series` and
  `/media/vod/movies`. ⚠️ Every `smart:` line searches all four, and a scan runs
  `ffprobe` on every match with no rate limit. The provider allows about 40
  requests a minute and playback shares that budget, so a broad line over the
  `.strm` files can break live TV. End each line with `in`: use
  `in /media/movies, /media/tv` for our own files, and only add a `/media/vod`
  path next to filters that match a few titles.
- **For VOD titles**, name one title's folder on a channel line:
  `Name = /media/vod/series/Show (Year) [tmdbid-N]`. Every episode costs provider
  requests at the first scan, and watching the channel uses a provider
  connection (see *Connection budget*).
- **Starting channel number** is 2100. The default, 3100, is inside the range the
  event channels use.
- A scan reads at most 20,000 files per library folder and drops the rest without
  saying so. On 2026-12-27 `/media/tv` held about 18,600 and vodlib about 53,500
  episodes, so `smart:` lines miss the shows late in the alphabet under
  `/media/vod/series`. A channel line naming the show's folder still works.
- Scans run in `celery` as root and the player in `app` as uid 568. The plugin's
  `/data/plugins/_data/telecastarr/state` folder must be owned by 568, or the
  player cannot write its playlists.

## Tunarr (channels from the Jellyfin library)

Schedules TV and movies from Jellyfin as channels with a guide, on trial beside
Telecastarr. Channels, schedules and sources live in its SQLite database, not in
git; volsync backs up the volume.

- **Library**: the Jellyfin server is its media source. `/media/tv` and
  `/media/movies` are mounted read-only at Jellyfin's paths, so Tunarr plays the
  file from disk. Jellyfin collections arrive as tags (`tags:"Star Wars
  Collection"`).
- **Players**: Dispatcharr reads
  `http://tunarr.equestria.svc.cluster.local:8000/api/channels.m3u`, and the
  guide from vodlib (next point). ⚠️ Give players the Dispatcharr lineup, never the public
  hostname: that one is behind the authentik login, which a player cannot pass.
- **Guide**: Tunarr sends season and episode only as `episode-num` tags, which
  UHF does not show, and has no setting for it. vodlib's
  `http://vodlib.equestria.svc.cluster.local:8080/tunarr/xmltv.xml` is the same
  guide with `S02E12 · ` in front of the episode title and description. When
  Tunarr is down it answers 502, and Dispatcharr keeps the guide it has.
- **No `.strm`**: its scanner ignores them and Jellyfin has no VOD library, so
  `/media/vod` is not mounted. vodlib sends VOD titles over the API instead (below).
- **Search**: it always runs its own bundled Meilisearch. It has no setting for
  an external one.
- **GPU**: VAAPI on a media worker's iGPU, one `i915` slot. HLS segments go to
  `/transcode` (an emptyDir), set in Settings > FFmpeg.

### VOD titles in Tunarr

After each pass, and on `POST /tunarr`, vodlib makes Tunarr hold every VOD
movie and episode as a Remote Stream, so a channel can fill in shows that are
not on disk. It sends the IPTV provider nothing.

**Left out:**

- **Local titles**: a movie or show in Jellyfin's *Movies* or *TV Shows*
  library (`TUNARR_LOCAL_LIBRARIES`), matched by TMDb id. A local show is left
  out whole, every season. This affects Tunarr only, not the `.strm` library or
  xcproxy.
- **Excluded titles** (`vod_exclude`, see *Excluding a title*).
- **No length**: Tunarr needs one up front. An episode without a TMDb runtime
  takes the longest one in its season, else in its show. A show with none at
  all is left out, and so is a movie with none. One already in Tunarr keeps the
  length it had.

**Playlists** (Tunarr's custom shows):

| Playlist | Contents |
| --- | --- |
| `Show (Year) S01` | one per season in episode order; specials are `S00` |
| the TMDb collection name | a franchise's films in release order, made once two qualify |
| `Movies 1990s` | a decade's films by title; a film with no release date is in none |

Episodes are titled `Show S01E02 - Name`, because the guide shows only the title.

**Each run** compares the catalog with what vodlib recorded (`vod_tunarr_*`)
and sends only the differences. A title that left the catalog, became local or
was excluded is removed. Playlists are updated in place, so schedules keep
pointing at them, and are deleted only when empty. When only a title's stream id
changes, the Remote Stream is updated and keeps its Tunarr id.

**A renumbered or rematched title keeps its Tunarr id too**, apart from the
known limits below. When TMDb
renumbers an episode, matches a show to another entry or gives a movie its id,
the Remote Stream that plays that stream id moves to the new identity and is
updated in place, and leaves and joins playlists accordingly (two episodes can
swap numbers). It is removed only if the new identity is local or excluded. If
two Remote Streams end up as one title, or one title takes over the number of
another whose stream has left, one of the two is deleted. When TMDb stops
listing a dated episode and lists another file under its number, the first one
goes back to being numbered by its date, and both keep their Tunarr ids (but
see the third known limit).

**A failed TMDb lookup removes nothing**, apart from the second and third known
limits below. The title is still in the catalog,
only without its metadata, runtime or TMDb id. If it is already in Tunarr it
keeps its Tunarr id, its place in the playlists and what was last sent, and only
its address is updated. vodlib recognises it by its stream id, or by the TMDb id
`vod_item` has for it. It is still removed if it leaves the catalog, becomes
local or is excluded. A title that is not in Tunarr yet waits only when there is
no runtime to give it, as for a new movie, or a show none of whose episodes has
one. So a new episode whose show lookup worked but whose season lookup failed (or
that TMDb does not list) is sent anyway, as `Show S01E02` with no episode name
and an estimated length (see *No length*). Once TMDb answers for it, the Remote
Stream is updated in place with its name and runtime (with no TMDb runtime, the
length does not shrink): a numbered episode keeps its number, and a dated one
moves from its date to TMDb's number.
`keptWithoutMetadata` in `GET /status` counts the kept titles; a high number
means TMDb is failing. A dated episode (a talk show) is also recognised by its
show and air date, so it survives a new stream id even without its number.

**Three known limits, accepted and not handled.** In the first two, the Remote
Stream is deleted and a new one made with a new Tunarr id, so a channel that
scheduled the title shows dead air in that slot until its schedule is rebuilt.

- A title's stream id and identity (its number, show match or TMDb id) change on
  the same pass. A dated episode whose number alone changes with it is not
  affected: its show and air date still find it.
- A numbered file is replaced by a dated-only file while a TMDb lookup is
  failing.
- vodlib has merged two provider listings into one show, one listing's TMDb
  lookup fails, and on the same pass TMDb renumbers an episode of the other
  listing onto a number a file of the first held. The other file takes over
  that file's Remote Stream and Tunarr id, and its own Remote Stream is deleted.
  The displaced file comes back with a new Tunarr id on the next good pass. A
  channel that scheduled either can play the wrong episode or show dead air
  until its schedule is rebuilt.

**An interrupted run** can leave a Remote Stream that Tunarr stored but never
confirmed. The next run looks for it by the address that was sent, even if its
title has since left or moved, and then updates or deletes it as usual.

**Nothing is changed** when Jellyfin cannot be read, a library is missing or
empty, a library holds vodlib's own files, or Jellyfin holds under half as many
titles as at the last run (to accept such a drop, delete the rows of
`vod_tunarr_local`), or when the catalog has no movies or no episodes.

`GET /status` on vodlib shows the last run (`tunarr`): `ok`, `partial` (hit the
30 minute limit; the next run carries on), `skipped`, `failed`, `disabled` or
`dry-run`, with counts including estimated and left-out titles. On 2026-12-31
that was about 12,400 movies and 45,200 episodes of 3,460 shows, in 5,850
season playlists; 1,150 movies and 173 shows were local, and 440 movies and 280
shows had no runtime. The first fill should take a quarter of an hour or so.

| Setting (vodlib) | Default | Meaning |
| --- | --- | --- |
| `TUNARR_SYNC` | `true` | `false` stops this sync. The guide at `/tunarr/xmltv.xml` stays, and what is already in Tunarr stays. |
| `XCPROXY_URL` | xcproxy's in-cluster address | what each Remote Stream points at; xcproxy redirects to the provider, so Tunarr's database holds no provider login |
| `TUNARR_LOCAL_LIBRARIES` | `Movies,TV Shows` | Jellyfin libraries that make a title local |
| `TUNARR_REQUESTS_PER_SECOND` | `200` | most requests a second to Tunarr |

**Expected, not faults:**

- A title that drops out and comes back gets a new Tunarr id. A channel that
  scheduled it shows dead air in that slot until the schedule is rebuilt.
- A channel sees playlist changes only when its schedule is rebuilt.
- Remote Streams are not in Tunarr's search. Find them through the playlists.
- With about 6,000 season playlists the channel's playlist picker is likely slow.
- A new title can answer 404 for up to an hour, until xcproxy reloads.
- ⚠️ Remote Streams play only on a channel using the experimental ErsatzTV
  backend (stream mode HLS, HLS Direct v2 or MPEG-TS). Each play takes one of
  the provider's two connections (see *Connection budget*).

## UHF Server

Records live TV for the UHF player apps. It holds no lineup: the apps send it the
stream to record, from the playlist they load from Dispatcharr.

- **Reach**: `https://uhf.<root domain>`, on the LAN or over the VPN with home
  DNS. Enter that address in each app: mDNS discovery does not find a pod.
- **Login**: the apps sign in with a UHF account. There is no server password, so
  the web app at the same address opens without one.
- **Recordings**: `dvr/uhf` on the TrueNAS media share. Commercial detection
  (Comskip) is on, under the pod's memory limit.
- **State**: `db.json` on a volsync-backed volume.

## Runbooks

The MCP route (`toolport-media`'s `ecm_*` and `toolhive-teamarr_*` tools) is the quickest; the UI
does the same.

**From a laptop** where the `toolport-media` OAuth door is not an option,
port-forward that profile's in-cluster door. It asks the caller for nothing
and needs only kubectl:

```bash
kubectl -n agents port-forward svc/vmcp-toolport-media-internal 18080:4483
# then speak streamable-HTTP MCP to http://127.0.0.1:18080/mcp
```

Tools that change several things at once (`apply_profile_to_channels`,
`delete_channel`...) return a preview and a `confirmation_token` first. Repeat
the identical call with the token within 300 s to apply it.

### "Something looks off" -- start here

```bash
python3 scripts/iptv-audit.py
```

It reads the same M3U/XMLTV Jellyfin does (no credentials) and lists channels
with no guide, dead "Channel No Longer Available" guides, West channels not
at +3h, and logos that are missing or 404. It does **not** catch a channel with
no guide link (Dispatcharr fills it with placeholders that the audit counts),
or a guide that runs out part-way through the day; see *Plan* 1.

### "The guide is blank for channel X"

**Blank on nearly every channel, with only Teamarr, Twitch and placeholder
rows left?** Celery beat is down, so no source has refreshed. The sources
still say `success`, but their `updated_at` has stopped moving. Check that
beat is running in the `celery` container (`pgrep -f '[d]ispatcharr beat'`)
and that `last_run_at` in `django_celery_beat_periodictask` is recent
(`scan-files` runs every few seconds). The entrypoint runs beat in the
background, so beat can die while the workers keep the container up. That
happened when Postgres refused a connection on 2026-11-06, and the guide ran
dry over the following week. The container's liveness probe now restarts it
within ~3 minutes of beat dying. If beat is still down, restart the container.
Beat catches up on overdue refreshes by itself.

0. **Blank only for part of the day, on many channels at once?** That's a
   source whose file reaches less far ahead than its refresh interval, not a
   bad link. Compare the source's last `<programme stop=...>` with its
   `updated_at` plus `refresh_interval`, and shorten the interval. The main
   provider's EPG did exactly this until 2026-09-26.
1. Get what Jellyfin sees:
   `curl -s http://dispatcharr.equestria.svc.cluster.local:9191/output/epg` and
   count `<programme channel="<number>">` — `ecm_get_epg_grid(channel_id=...)`
   is filtered client-side over a small window and is not reliable for this.
2. `ecm_get_channel` → its tvg-id. Look that id up in the sources (download the
   XMLTV and grep `<channel id="...">`); pick a row with programmes.
3. `ecm_link_channel_epg(channel_id, tvg_id=...)`, then **`ecm_refresh_epg` on
   that row's source** and re-check step 1.
4. If the whole locals block is blank, `curl -sI` the EPG source URLs first — a
   dead source still reports `success` in Dispatcharr.

### "Channel X plays nothing"

0. Stop everything else that is playing and wait a minute, then retry. A `503`
   while two other main-provider channels are open is the connection budget,
   not a dead channel (see *Connection budget*).
1. `ecm_get_streams_for_channel`. Zero streams = provider re-numbering.
2. `ecm_bulk_search_streams` with the network name (and `WEST` for a West
   channel), filtered to the main provider's account. `ecm_add_stream_to_channel`
   a primary and a backup.
3. Probe **one at a time** (`ecm_probe_single_stream`). The provider throttles
   parallel connections: an 8-way bulk probe passes the first 8 streams and
   fails every one after, which looks like a dead lineup but is not.

### "Logo missing"

- A logo URL that 404s (`/api/channels/logos/<id>/cache/`) means the logo
  row is gone, not that the image host is down. Teamarr's
  `cleanup_unused_logos` deletes logos of channels it no longer manages. A
  team/event channel with a 404 logo is usually one Teamarr has lost track of.

- Regular channel: ECM UI → select channels → *Set Logo from EPG*. (The MCP
  `set_logo_from_epg` is broken, see below.)
- Event channel: the event template's `event_channel_logo_url`
  (`{league_code}/{away_team|pascal}/{home_team|pascal}/logo.png?...`) resolved
  against `art_base_url`. A template with an empty logo URL gives a logo-less
  channel.
- Team channel: template 2's `team_channel_logo_url`; run a Teamarr generation.

### Adding a team channel

Expect a logo or two to 404 after the first generation that creates new
channels. That run's `[CLEANUP] Removed N unused logo(s)` step races the
channel creation. Generate again, up to twice, and re-run
`scripts/iptv-audit.py`. game-thumbs itself is fine; test it directly with
`<art_base_url>/<league>/<TeamPascal>/logo.png?style=1&logo=true&fallback=true`.
The team channel `channel_id` convention is `<TeamPascal>.<league slug>`
(e.g. `NorthCarolinaTarHeels.usa.ncaa.w.1`).

`POST /api/v1/teams` (or toolport-media's `teamarr` server) with the provider team id from
`GET /api/v1/cache/teams/search?q=...`, `template_id: 2`,
`managed_channel_enabled: true` and a `managed_channel_number` in 409-4xx. Then
`POST /api/v1/epg/generate` with body `{}`. If it reports *"Requested channel
number N is already occupied"* after you freed the number, Teamarr is using a
stale cached channel list: `GET /api/v1/channels/reconciliation/status` clears
it, then generate again.

## Traps

- **Teamarr settings PUTs are not partial.** `PUT /api/v1/settings/dispatcharr`
  with only the fields you mean to change **nulls `default_channel_profile_ids`
  and `default_channel_group_id`**. Always send the whole block you read back —
  or use teamarr-mcp's `update_settings` tool, which does the read-merge-write.
  The fields that must survive: `epg_id` (the Teamarr source),
  `default_channel_profile_ids`, `default_channel_group_id`,
  `managed_team_channel_group_id`, `managed_team_channel_profile_ids` (the
  Sports group and its profile) and `cleanup_unused_logos: true`.
- **ECM MCP write tools that resolve targets first return
  `401 Not authenticated`** — `update_channel`, `set_logo_from_epg`,
  `match_channels_epg`, `refresh_all_epg`, `reorder_streams` and others. Upstream
  bug in 0.18.x: `guarded_run` resolves targets outside the sidecar's
  `claim_context`, so the backend call goes out without credentials. Workarounds:
  **`bulk_commit_channels`** covers most of them: `updateChannel` (with `data:
  {name, logo_id, ...}`), `addStreamToChannel`, `removeStreamFromChannel` and
  `reorderChannelStreams` (`streamIds`) all work, in one atomic batch behind a
  preview token. Otherwise: `assign_channel_numbers` for renumbering,
  `link_channel_epg` for EPG links, `refresh_epg` (single source), and
  `create_logo` + `updateChannel{logo_id}` for logos.
- **The same `tvg_id` can exist in several EPG sources.** The provider EPG
  re-publishes other guides' ids, e.g. `USA.Network.HD.(Pacific).us2` exists
  in both the provider EPG (with the *East* schedule) and the West supplement.
  `ecm_link_channel_epg(tvg_id=...)` picks one of them without telling you.
  **Link by `epg_data_id`** whenever the id isn't unique, and check the source.
  Read-only: `EPGData.objects.filter(tvg_id=...)` in `manage.py shell` on the
  dispatcharr pod.
- **Gracenote station ids repeat across the gracenote sources.** Canadian
  border stations (CBLT, CFTO, CITY, OMNI, TVO, YES TV) are also in Gracenote
  US and US Locals. On 2026-09-24 a `tvg_id` link sent 7 Canada channels to
  the US sources. Relink by the Canada row's `epg_data_id`.
- **`ecm_match_channels_epg` against the provider/aggregator sources
  OOM-kills ECM.** ECM's limit is 512Mi, and the provider EPG alone is 37k
  channels. While ECM restarts, every call returns "All connection attempts
  failed", and probes report that as an error, not a failure. Match against
  one small source, or grep the XMLTV yourself and use `link_channel_epg`.
- **Linking doesn't load programmes.** After `ecm_link_channel_epg`, run
  `ecm_refresh_epg` on that row's source. Gracenote US takes a few minutes
  because the file is several GB.
- **ECM MCP cannot touch EPG sources, M3U accounts or backups** (403 "a human
  operator admin is required") — deliberate and hard-coded. Use the UI, or
  Dispatcharr's own REST API: port-forward `svc/dispatcharr` 9191 and get a JWT
  from `POST /api/accounts/token/` with the `dispatcharr` Secret's `username` and
  `password`. The 2026-09-25/26 source and guide changes were made that way.
- **A new M3U account stops at `pending_setup`** once its groups load ("Please
  select groups or refresh M3U to complete setup"). No streams arrive until you
  refresh it: `POST /api/m3u/refresh/<id>/`, or the UI's refresh button.
- **A guide source must refresh more often than its file's horizon.** Sources
  differ: gracenote reaches 7 days ahead and mybunny well over a day, but the
  main provider's EPG reaches only ~28 h and Pluto's well under a day, so both
  are on 6 h. Dispatcharr doesn't warn when a guide runs out, so channels just
  go blank until the next refresh.
- **ECM's scheduled probe runs at 03:00**, inside the shed window, so it has
  never run; its EPG/M3U refresh tasks show `last run: None` for the same
  reason. Dispatcharr's own refresh schedules are what actually keep data fresh.
- **ECM's "M3U Change Monitor"** fires every 6 minutes and has left 10k+ unread
  notifications; they are noise.
