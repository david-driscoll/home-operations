# Home Operations

The estate: the clusters, Dockge hosts and networks this repo runs, and how people and devices reach them. Terms are grouped by area. Each area grows as its terms settle.

## Client access (NetBird and Tailscale)

**Client device**:
A person's phone, laptop or TV that reaches the estate as a user, not as a server.
_Avoid_: Endpoint, node (when you mean a person's device)

**Device name**:
A NetBird device's own name, `<device>.nbd.<root domain>`, which other NetBird devices can reach it by.
_Avoid_: Peer FQDN, NetBird hostname

**Backplane**:
The servers and the traffic between them (storage, secrets, monitoring, admin). It stays on Tailscale and is never offered to client devices.
_Avoid_: Infrastructure network, server mesh

**User group**:
One of the four groups a person belongs to (admins, family, friends, media-managers). It decides what their client devices may reach.
_Avoid_: Role (a NetBird role is a different thing), team

**Device group**:
A group a device joins because of how it enrolled rather than who owns it: gateways, Apple TVs, DNS servers, in-cluster routers.
_Avoid_: Tag (that is the Tailscale word)

**Self group**:
A group holding exactly one person's own devices, so those devices can reach each other and nobody else's.
_Avoid_: Personal group, user group

**Invite**:
A time-limited link that creates one person's NetBird login and places them in their user group.
_Avoid_: Signup link, setup-key link

**Setup key**:
A shared secret that enrols a device without a person logging in, placing it in a device group.
_Avoid_: Auth key (that is the Tailscale word), enrolment token

**Gateway**:
A NetBird peer on a Dockge host that carries client traffic into its site's LAN. The gateways of one Dockge site stack (home, gulf-of-mexico, ocracoke) form one group and together serve as one exit node.
_Avoid_: Subnet router, routing peer (when you mean a home gateway), bridge

**In-cluster router**:
A NetBird peer running inside Equestria that offers a second way to the cluster's entry points when the gateways are down, and a further way out through the home exit node.
_Avoid_: Operator, k8s gateway

**Site LAN**:
The local network at one physical site (home, ocracoke, alpha-site's), reached through that site's gateways.
_Avoid_: Subnet, VLAN

**Exit node**:
A site's way out to the internet that a client device may choose to send all of its internet traffic through: that site stack's gateways, plus the in-cluster routers for home. The client uses whichever of them it reaches best.
_Avoid_: VPN server, egress

**Region exit**:
An exit node that leaves the internet through Mullvad, in a region family choose, rather than through a site. There are five, named after the Wonderbolts (spitfire, soarin, fleetfoot, misty-fly, high-winds), each offered on both NetBird and Tailscale. Family and admins may use them on both overlays, friends on NetBird only (Tailscale's grant is `group:family`); only family and admins change their region. A region exit fails closed: while its tunnel is down, nothing leaves. On both overlays its DNS resolves at home, through Technitium, so home names work but geo-DNS sees home; only the traffic leaves from the region. On NetBird, IPv6 bypasses it (ADR 0005).
_Avoid_: VPN exit node, Mullvad exit (that was Tailscale's add-on), Wonderbolt (the name of one, not the kind)

**Region**:
The Mullvad country, optionally narrowed to a city, that a region exit currently leaves from. It is shared: changing it moves everyone using that region exit.
_Avoid_: Location, server (a region spans many Mullvad servers)

**Region picker**:
The app at `wonderbolts.<root domain>` where family, admins and friends see every region exit's region and availability, and where family and admins change one. Friends only look.
_Avoid_: VPN UI, Mullvad UI, Wonderbolts (the hostname, not a name for the app), dashboard

**Relay**:
A server that forwards encrypted traffic between two peers that cannot connect directly.
_Avoid_: TURN server, DERP (Tailscale's equivalent)

**Home relay**:
The relay at home, whose name only resolves through the estate's private DNS.
_Avoid_: Peer relay (Tailscale's feature, which NetBird does not have)

**Management server**:
The NetBird control plane: it holds the account, the peers, the policy and the logins. Only one host runs it at a time.
_Avoid_: Coordinator, controller, NetBird server (ambiguous with relays)

**Primary host**:
The edge host that normally runs the management server.
_Avoid_: Master, main server

**Standby host**:
The edge host that stays passive, ready to take over the management server on failover.
_Avoid_: Replica, secondary (it holds no live copy)

**DNS lease**:
The public record for the management server's name. Whichever host it points to is the one allowed to run the management server.
_Avoid_: Lock, leader election

**Fence**:
A host's refusal to run the management server unless the DNS lease points at it.
_Avoid_: Guard, lockout

**Failover**:
Moving the DNS lease from the primary host to the standby host because the primary has failed. It happens automatically.
_Avoid_: Switchover (a planned move)

**Promotion**:
A host starting its management server because the DNS lease now points at it, after first restoring the newest snapshot.
_Avoid_: Takeover, election

**Demotion**:
A host stopping its management server, and dropping the client connections it held, because the DNS lease no longer points at it. Part of every failover and failback.
_Avoid_: Shutdown, fail-out

**Failback**:
The deliberate, manual return of the DNS lease to the primary host after a failover.
_Avoid_: Restore, revert

**DNS sidecar**:
A NetBird peer living next to a Technitium server, so client devices can query that server directly over NetBird.
_Avoid_: DNS gateway, resolver peer

## Apps and their names

**App route**:
An app's name under the root domain (`<app>.<root domain>`), reached on the LAN or through a gateway.
_Avoid_: Internal URL, LAN URL

**SGC**:
Stargate Command, the namespace in Equestria that holds identity and home automation (Authentik, Home Assistant, Matter, Mosquitto, chrony). Its apps that are not primary services are named under `sgc.<root domain>`. It was once a cluster of its own; that cluster is retired, and nothing else is called SGC.
_Avoid_: SGC cluster (retired), Stargate Command cluster

**Short name**:
An app's name on its own (`jellyfin`), which a client device completes to the app's app route on every network.
_Avoid_: Hostname, single-label name, alias

**Tailnet route**:
An app's name on the tailnet (`<app>.<tailnet>`), reached only from Tailscale. It redirects to the app's app route, except for the few apps that keep serving there.
_Avoid_: Tailscale URL, MagicDNS name (when you mean an app)

**App service**:
An app's NetBird-only name (`<app>.nb.<root domain>`), reachable only from NetBird devices in the app's access policy groups. Like a tailnet route, it redirects to the app route unless the app keeps serving there.
_Avoid_: NetBird URL, private service (NetBird's general mechanism, of which this is one use)

**Access policy**:
The list of user groups an app declares in its definition as allowed to use it. An app that declares none gets no app service.
_Avoid_: ACL, permissions

**Proxy cluster**:
The NetBird reverse proxy in Equestria that serves app services and nbidp, known by its cluster address `ek.<root domain>`.
_Avoid_: nbidp (that is one service it serves), ingress

**nbidp**:
The passwordless "log in with NetBird" path on Authentik, which recognises a person by the NetBird device they are using.
_Avoid_: NetBird SSO, NetBird login (that is NetBird's own login)

## Network map

**Network map**:
The single picture of the estate's networks (the UniFi site LANs, the tailnet, NetBird) and the machines and apps on them, refreshed hourly to show the estate as it is now.
_Avoid_: Topology, inventory, CMDB

**Machine**:
One physical or virtual computer, appearing once in the network map however many networks it is on. A container or VM with its own network presence (a NetBird gateway container, an LXC) is its own machine, hosted on another.
_Avoid_: Device, host, node (when you mean the computer itself)

**Physical host**:
The physical machine that a machine runs on: itself for bare metal, the Proxmox box for a VM or container. Machines on one physical host fail together, so copies of the same data belong on different ones.
_Avoid_: Zone (the Kubernetes label that records it), hypervisor, server

**Interface**:
A machine's presence on one network, with its address there: a UniFi client on one VLAN, a Tailscale device, a NetBird peer. A machine has one interface per network it is on.
_Avoid_: Membership, NIC, peer (when you mean the presence rather than the machine)

**App**:
One thing people use (Jellyfin, Authentik), shown once in the network map with its app route, tailnet route and app service, and linked to the machine that runs it.
_Avoid_: Service, endpoint, workload (when you mean the app as people know it)

**Entry point**:
The thing listening where one of an app's names leads: the Traefik in front of Equestria or a Dockge host for an app route, a Tailscale Service for a tailnet route, the proxy cluster for an app service.
_Avoid_: Ingress, frontend, load balancer (when you mean the role rather than the box)

**Declared**:
What the repo on main says the estate should have: the machines, apps, policies and routes written down in code and manifests.
_Avoid_: Desired, intended, config (the control planes' live settings are observed, not declared)

**Observed**:
What the control planes and hosts report right now, as of the network map's last refresh.
_Avoid_: Actual, live, discovered

**Drift**:
A difference between declared and observed: something declared but not observed, observed but not declared, or both with different details.
_Avoid_: Mismatch, discrepancy, out of sync

**Reach**:
Permission for one thing (a user group, a machine) to connect to another (a machine, an app, a network), granted by a Tailscale grant, a NetBird policy, a UniFi firewall zone policy or an app's access policy. Reach says what is allowed, not what is routable.
_Avoid_: Access (ambiguous with access policy), connectivity, permission

**Path**:
The chain of interfaces, gateways, routers and entry points that traffic from one thing to another crosses, where every hop is both routed and permitted by reach. A route without reach, or reach without a route, is drift, not a path.
_Avoid_: Route (one hop of a path), flow, connection

## Agents

**Agent browser**:
The one shared, human-viewable web browser that agents drive and a human can watch and take over at any time.
_Avoid_: Remote browser, headless browser, Chrome (when you mean this shared browser)

**Browser profile**:
The agent browser's stored state: cookies, site storage and the logins it holds. It is not a toolport profile.
_Avoid_: Profile (unqualified), user data dir, session

**Login**:
A site's signed-in state held in the browser profile. Only a human ever creates one. An agent only reuses it and never types credentials.
_Avoid_: Session (ambiguous with an agent session), credentials, auth

**Take over / hand back**:
A human taking control of the agent browser from an agent, and returning it. Only one of them drives at a time.
_Avoid_: Interrupt, pause, steal control

## Tasks and reminders

**Task**:
Something a person has to do. Donetick holds every task and is the only place one can be removed.
_Avoid_: Chore (Donetick's word), to-do, reminder (when you mean the task, not how the phone shows it)

**Capture**:
A task created from the phone, by Siri or by hand in Reminders. A capture given no date is due the day it was captured.
_Avoid_: Inbox item, quick add

**Active task**:
An open task that has a due date. Active tasks are the only ones shown on the owner's phone and calendar.
_Avoid_: Scheduled task, dated task

**Backlog task**:
An open task with no due date. It stays in Donetick, off the phone and the calendar, until it is given a date.
_Avoid_: Someday task, undated reminder

**Current task**:
An active task due today or earlier. Only current tasks roll.
_Avoid_: Overdue task (a task due today is current but not overdue)

**Timed task**:
An active task due at an exact time rather than on a day. It is shown at that time, and rolls like any other current task only once that time has passed.
_Avoid_: Appointment, alarm

**House task**:
A task that belongs to the household rather than to one person. Family see and tick off house tasks, backlog included, in the shared House Tasks list. In Donetick it is a task in the "House Tasks" project.
_Avoid_: Family chore, shared reminder

**Task event**:
The calendar entry that stands for one active task. It is display only, and goes away when the task is completed.
_Avoid_: Time block, reminder event, appointment

**Workday**:
A Monday to Friday that is neither a public holiday nor a day off.
_Avoid_: Weekday (a holiday is a weekday but not a workday)

**Day off**:
A day the owner marks as not working, which then behaves like a weekend.
_Avoid_: PTO, vacation mode

**Work hours**:
8:30 AM to 5:30 PM on a workday. Current tasks are held back until work hours end.
_Avoid_: Office hours, busy time

**Window**:
A stretch of the day when current tasks are put in front of the owner: 7:00 to 8:30 AM and 5:30 to 10:00 PM on a workday, 7:00 AM to 10:00 PM on any other day.
_Avoid_: Slot (a half-hour position inside a window), focus time

**Roll**:
Moving a current task's task event forward while the task stays open: every half hour inside a window, across work hours to the evening, and at 10:00 PM to the next morning. The task's due date does not change.
_Avoid_: Snooze, reschedule, postpone

## Coder workspaces

**Coder workspace image**:
The container image a Coder workspace starts from, holding the tools and agent skills the dotfiles ask for. It is not the Pulumi workspace image, which Stacks run in.
_Avoid_: Workspace image (unqualified), base image, dev container

**Home volume**:
The one part of a Coder workspace that survives a stop: its owner's home directory. Whatever the Coder workspace image keeps at that path is hidden by it.
_Avoid_: Home PVC, workspace disk
