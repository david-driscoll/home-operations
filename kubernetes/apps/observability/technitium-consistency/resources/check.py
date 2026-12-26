"""Compare the DNS answers every Technitium node gives with the primary's.

Zone serials and versions can agree while a node serves an old copy of a
zone. So this asks the real question, over DNS, the way a client would.

Each round:

1. Lists the records of each zone in ZONES from the cluster primary's admin
   API (read-only token), keeping the enabled ones of CHECK_TYPES. A wildcard
   owner is asked as WILDCARD_LABEL.<rest>. EXTRA_QUERIES and the lines of
   QUERIES_FILE are always added.
   If the listing fails, the last good list is reused and
   technitium_consistency_listing_ok drops to 0.
2. Asks every (name, type) of REFERENCE (the svc:dns-primary VIP, which
   follows the primary) and of every node in SERVERS, over TCP, RD set.
3. A node's answer differs when its rcode or its set of answer-section
   records (owner, type, data; TTL ignored) is not the reference's. A query
   that fails is counted as an error, not a difference.

Serves the result of the last round as Prometheus metrics on METRICS_PORT.
Standard library only. Never prints the token.
"""

import ipaddress
import json
import os
import queue
import random
import socket
import struct
import sys
import threading
import time
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

TYPE_CODES = {"A": 1, "NS": 2, "CNAME": 5, "SOA": 6, "PTR": 12, "MX": 15, "TXT": 16, "AAAA": 28, "SRV": 33, "CAA": 257}
TYPE_NAMES = {code: name for name, code in TYPE_CODES.items()}
RCODES = {0: "NOERROR", 1: "FORMERR", 2: "SERVFAIL", 3: "NXDOMAIN", 4: "NOTIMP", 5: "REFUSED"}


def env_list(name: str, default: str = "") -> list[str]:
    return [item.strip() for item in os.environ.get(name, default).split(",") if item.strip()]


def parse_endpoint(value: str) -> tuple[str, int]:
    """host[:port], port 53 by default."""
    host, _, port = value.rpartition(":")
    return (host, int(port)) if host else (value, 53)


API_URL = os.environ.get("TECHNITIUM_API_URL", "").rstrip("/")
TOKEN = os.environ.get("TECHNITIUM_TOKEN", "")
QUERIES_FILE = os.environ.get("QUERIES_FILE", "")  # "name TYPE" per line, added like EXTRA_QUERIES
ZONES = env_list("ZONES")
CHECK_TYPES = set(env_list("CHECK_TYPES", "A,AAAA,CNAME,TXT,MX,SRV,CAA,PTR"))
EXTRA_QUERIES = env_list("EXTRA_QUERIES")  # name/TYPE,...
# Zones whose SOA serial is exported per server. Only zones a node is
# authoritative for: a Forwarder zone's SOA query is forwarded upstream, so it
# would report the public zone's serial, not ours.
SOA_ZONES = env_list("SOA_ZONES")
REFERENCE = parse_endpoint(os.environ["REFERENCE"])
SERVERS = {name: parse_endpoint(addr) for name, _, addr in (s.partition("=") for s in env_list("SERVERS"))}
INTERVAL_SECONDS = int(os.environ.get("INTERVAL_SECONDS", "120"))
CONNECTIONS_PER_SERVER = int(os.environ.get("CONNECTIONS_PER_SERVER", "4"))
QUERY_TIMEOUT_SECONDS = float(os.environ.get("QUERY_TIMEOUT_SECONDS", "5"))
MAX_MISMATCH_SERIES = int(os.environ.get("MAX_MISMATCH_SERIES", "20"))
WILDCARD_LABEL = os.environ.get("WILDCARD_LABEL", "dns-consistency-wildcard")
METRICS_PORT = int(os.environ.get("METRICS_PORT", "8080"))
ONCE = os.environ.get("ONCE", "") == "1"

REFERENCE_NAME = "reference"


# --- DNS wire format -------------------------------------------------------


def encode_name(name: str) -> bytes:
    out = b""
    for label in name.rstrip(".").split("."):
        raw = label.encode("idna") if not label.isascii() else label.encode()
        out += bytes([len(raw)]) + raw
    return out + b"\x00"


def build_query(query_id: int, name: str, qtype: int) -> bytes:
    # RD set, as a client sends it: the answer is what a client would get.
    header = struct.pack("!HHHHHH", query_id, 0x0100, 1, 0, 0, 0)
    return header + encode_name(name) + struct.pack("!HH", qtype, 1)


def read_name(message: bytes, offset: int) -> tuple[str, int]:
    labels: list[str] = []
    end = None
    hops = 0
    while True:
        length = message[offset]
        if length & 0xC0 == 0xC0:
            if end is None:
                end = offset + 2
            offset = ((length & 0x3F) << 8) | message[offset + 1]
            hops += 1
            if hops > 64:
                raise ValueError("compression loop")
            continue
        if length == 0:
            offset += 1
            break
        labels.append(message[offset + 1 : offset + 1 + length].decode("ascii", "backslashreplace"))
        offset += 1 + length
    return (".".join(labels).lower() + "."), (end if end is not None else offset)


def decode_rdata(message: bytes, rtype: int, start: int, length: int) -> str:
    rdata = message[start : start + length]
    if rtype == 1:
        return str(ipaddress.IPv4Address(rdata))
    if rtype == 28:
        return str(ipaddress.IPv6Address(rdata))
    if rtype in (2, 5, 12):
        return read_name(message, start)[0]
    if rtype == 15:
        return f"{struct.unpack('!H', rdata[:2])[0]} {read_name(message, start + 2)[0]}"
    if rtype == 33:
        priority, weight, port = struct.unpack("!HHH", rdata[:6])
        return f"{priority} {weight} {port} {read_name(message, start + 6)[0]}"
    if rtype == 16:
        strings, i = [], 0
        while i < len(rdata):
            strings.append(rdata[i + 1 : i + 1 + rdata[i]].decode("utf-8", "backslashreplace"))
            i += 1 + rdata[i]
        return json.dumps(strings)
    if rtype == 6:
        mname, offset = read_name(message, start)
        rname, offset = read_name(message, offset)
        return f"{mname} {rname} " + " ".join(str(v) for v in struct.unpack("!IIIII", message[offset : offset + 20]))
    return rdata.hex()


def parse_response(message: bytes, query_id: int) -> tuple[str, frozenset]:
    rid, flags, qdcount, ancount, _, _ = struct.unpack("!HHHHHH", message[:12])
    if rid != query_id:
        raise ValueError("response id mismatch")
    offset = 12
    for _ in range(qdcount):
        offset = read_name(message, offset)[1] + 4
    answers = set()
    for _ in range(ancount):
        owner, offset = read_name(message, offset)
        rtype, _, _, rdlength = struct.unpack("!HHIH", message[offset : offset + 10])
        offset += 10
        answers.add((owner, TYPE_NAMES.get(rtype, str(rtype)), decode_rdata(message, rtype, offset, rdlength)))
        offset += rdlength
    return RCODES.get(flags & 0x0F, str(flags & 0x0F)), frozenset(answers)


class TcpResolver:
    """One TCP connection to one server, reused for sequential queries."""

    def __init__(self, endpoint: tuple[str, int]):
        self.endpoint = endpoint
        self.sock: socket.socket | None = None

    def close(self) -> None:
        if self.sock is not None:
            self.sock.close()
            self.sock = None

    def _recv_exact(self, count: int) -> bytes:
        data = b""
        while len(data) < count:
            chunk = self.sock.recv(count - len(data))
            if not chunk:
                raise ConnectionError("connection closed")
            data += chunk
        return data

    def _ask_once(self, name: str, qtype: int) -> tuple[str, frozenset]:
        if self.sock is None:
            self.sock = socket.create_connection(self.endpoint, timeout=QUERY_TIMEOUT_SECONDS)
        query_id = random.randint(0, 0xFFFF)
        payload = build_query(query_id, name, qtype)
        self.sock.sendall(struct.pack("!H", len(payload)) + payload)
        length = struct.unpack("!H", self._recv_exact(2))[0]
        return parse_response(self._recv_exact(length), query_id)

    def ask(self, name: str, qtype: int) -> tuple[str, frozenset]:
        try:
            return self._ask_once(name, qtype)
        except (OSError, ValueError, struct.error):
            # A server may close an idle or reused connection: retry once fresh.
            self.close()
            try:
                return self._ask_once(name, qtype)
            except (OSError, ValueError, struct.error):
                self.close()
                raise


def ask_all(endpoint: tuple[str, int], queries: list[tuple[str, str]]) -> dict:
    """Answers for every query from one server; an exception stands for an error."""
    results: dict = {}
    work: queue.Queue = queue.Queue()
    for item in queries:
        work.put(item)

    def worker() -> None:
        resolver = TcpResolver(endpoint)
        try:
            while True:
                try:
                    name, rtype = work.get_nowait()
                except queue.Empty:
                    return
                try:
                    results[(name, rtype)] = resolver.ask(name, TYPE_CODES[rtype])
                except Exception as error:  # noqa: BLE001 -- recorded per query
                    results[(name, rtype)] = error
        finally:
            resolver.close()

    threads = [threading.Thread(target=worker, daemon=True) for _ in range(CONNECTIONS_PER_SERVER)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    return results


# --- record listing --------------------------------------------------------


def api(path: str, params: dict) -> dict:
    url = f"{API_URL}/api/{path}?" + urllib.parse.urlencode(params)
    request = urllib.request.Request(url, headers={"Authorization": f"Bearer {TOKEN}", "Accept": "application/json"})
    with urllib.request.urlopen(request, timeout=60) as response:
        payload = json.load(response)
    if payload.get("status") != "ok":
        raise RuntimeError(f"{path}: {payload.get('status')}: {payload.get('errorMessage')}")
    return payload.get("response") or {}


def query_name(owner: str) -> str:
    """The name to ask for an owner: a wildcard is asked through a label of its own."""
    name = owner.lower().rstrip(".")
    if name.startswith("*."):
        name = f"{WILDCARD_LABEL}.{name[2:]}"
    return name + "."


def list_queries() -> list[tuple[str, str]]:
    wanted: set[tuple[str, str]] = set()
    if not API_URL:
        return []
    for zone in ZONES:
        records = api("zones/records/get", {"domain": zone, "zone": zone, "listZone": "true"}).get("records", [])
        for record in records:
            if record.get("disabled") or record.get("type") not in CHECK_TYPES:
                continue
            wanted.add((query_name(record["name"]), record["type"]))
    return sorted(wanted)


def extra_queries() -> list[tuple[str, str]]:
    out = []
    items = list(EXTRA_QUERIES)
    if QUERIES_FILE:
        with open(QUERIES_FILE, encoding="utf-8") as handle:
            items += ["/".join(line.split()[:2]) for line in handle if line.strip() and not line.startswith("#")]
    for item in items:
        name, _, rtype = item.partition("/")
        out.append((query_name(name), (rtype or "A").upper()))
    return out


# --- metrics ---------------------------------------------------------------


def label_value(value: str) -> str:
    return value.replace("\\", "\\\\").replace('"', '\\"').replace("\n", "\\n")


class Metrics:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.text = ""
        self.last_success = 0.0

    def set(self, text: str) -> None:
        with self.lock:
            self.text = text

    def get(self) -> str:
        with self.lock:
            return self.text


METRICS = Metrics()
LAST_GOOD_QUERIES: list[tuple[str, str]] = []


def render(lines: list[tuple[str, str, str, dict, float]]) -> str:
    out, seen = [], set()
    for name, kind, help_text, labels, value in lines:
        if name not in seen:
            out.append(f"# HELP {name} {help_text}")
            out.append(f"# TYPE {name} {kind}")
            seen.add(name)
        label_text = ",".join(f'{k}="{label_value(str(v))}"' for k, v in labels.items())
        out.append(f"{name}{{{label_text}}} {value}" if label_text else f"{name} {value}")
    return "\n".join(out) + "\n"


def run_round() -> None:
    global LAST_GOOD_QUERIES
    started = time.time()
    lines: list = []
    listing_ok = 1
    try:
        listed = list_queries()
        if API_URL and not listed:
            raise RuntimeError("the record listing returned nothing")
        LAST_GOOD_QUERIES = listed
    except Exception as error:  # noqa: BLE001
        listing_ok = 0
        print(f"ERROR listing records: {error}", file=sys.stderr, flush=True)
    queries = sorted(set(LAST_GOOD_QUERIES) | set(extra_queries()))
    soa_queries = [(zone.lower().rstrip(".") + ".", "SOA") for zone in SOA_ZONES]

    success = 0
    if queries:
        endpoints = {REFERENCE_NAME: REFERENCE, **SERVERS}
        answers: dict = {}
        threads = [
            threading.Thread(
                target=lambda n=n, e=e: answers.__setitem__(n, ask_all(e, queries + soa_queries)), daemon=True
            )
            for n, e in endpoints.items()
        ]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join()

        reference = answers[REFERENCE_NAME]
        reference_errors = sum(1 for q in queries if isinstance(reference.get(q), Exception))
        # The round only counts if the reference answered nearly everything:
        # otherwise there is nothing to compare against.
        success = 1 if reference_errors <= len(queries) * 0.05 else 0
        if not success:
            print(f"ERROR reference failed {reference_errors}/{len(queries)} queries", file=sys.stderr, flush=True)

        for server in SERVERS:
            got = answers[server]
            errors = mismatched = compared = 0
            examples = []
            for q in queries:
                ref, have = reference.get(q), got.get(q)
                if isinstance(have, Exception):
                    errors += 1
                elif isinstance(ref, Exception):
                    continue
                elif have != ref:
                    compared += 1
                    mismatched += 1
                    examples.append(q)
                    print(
                        f"DIFF {server} {q[0]} {q[1]}: primary {ref[0]} {sorted(ref[1])} / {server} {have[0]} {sorted(have[1])}",
                        flush=True,
                    )
                else:
                    compared += 1
            lines.append(
                (
                    "technitium_consistency_mismatched_queries",
                    "gauge",
                    "Queries whose answer differs from the primary's.",
                    {"server": server},
                    mismatched if success else "NaN",
                )
            )
            lines.append(
                (
                    "technitium_consistency_query_errors",
                    "gauge",
                    "Queries the server did not answer.",
                    {"server": server},
                    errors,
                )
            )
            lines.append(
                (
                    "technitium_consistency_compared_queries",
                    "gauge",
                    "Queries answered by both the server and the primary.",
                    {"server": server},
                    compared,
                )
            )
            for name, rtype in examples[:MAX_MISMATCH_SERIES] if success else []:
                lines.append(
                    (
                        "technitium_consistency_mismatch",
                        "gauge",
                        "1 for a name and type answered differently from the primary (at most MAX_MISMATCH_SERIES a server).",
                        {"server": server, "name": name.rstrip("."), "type": rtype},
                        1,
                    )
                )

        for server, got in answers.items():
            for zone_name, _ in soa_queries:
                result = got.get((zone_name, "SOA"))
                if isinstance(result, tuple):
                    for _, rtype, data in result[1]:
                        if rtype == "SOA":
                            serial = data.split()[2]
                            lines.append(
                                (
                                    "technitium_consistency_soa_serial",
                                    "gauge",
                                    "The zone's SOA serial as the server answers it.",
                                    {"server": server, "zone": zone_name.rstrip(".")},
                                    serial,
                                )
                            )

    finished = time.time()
    if success:
        METRICS.last_success = finished
    lines += [
        ("technitium_consistency_queries", "gauge", "(name, type) pairs compared per server.", {}, len(queries)),
        (
            "technitium_consistency_listing_ok",
            "gauge",
            "1 if this round's record listing from the primary API succeeded.",
            {},
            listing_ok,
        ),
        (
            "technitium_consistency_run_success",
            "gauge",
            "1 if the last round could compare against the primary.",
            {},
            success,
        ),
        (
            "technitium_consistency_run_duration_seconds",
            "gauge",
            "Duration of the last round.",
            {},
            round(finished - started, 3),
        ),
        (
            "technitium_consistency_last_run_timestamp_seconds",
            "gauge",
            "When the last round finished.",
            {},
            round(finished),
        ),
        (
            "technitium_consistency_last_success_timestamp_seconds",
            "gauge",
            "When the last successful round finished.",
            {},
            round(METRICS.last_success),
        ),
    ]
    METRICS.set(render(lines))
    print(
        f"round: {len(queries)} queries, listing_ok={listing_ok}, success={success}, {finished - started:.1f}s",
        flush=True,
    )


class Handler(BaseHTTPRequestHandler):
    def do_GET(self) -> None:
        if self.path == "/metrics":
            body, status = METRICS.get().encode(), 200
        elif self.path == "/healthz":
            body, status = b"ok\n", 200
        else:
            body, status = b"not found\n", 404
        self.send_response(status)
        self.send_header("Content-Type", "text/plain; version=0.0.4")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *_args) -> None:
        pass


def main() -> int:
    if ONCE:
        run_round()
        sys.stdout.write(METRICS.get())
        return 0
    server = ThreadingHTTPServer(("", METRICS_PORT), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    while True:
        started = time.monotonic()
        try:
            run_round()
        except Exception as error:  # noqa: BLE001 -- keep serving; the stale alert covers a stuck loop
            print(f"ERROR round failed: {error}", file=sys.stderr, flush=True)
        time.sleep(max(5.0, INTERVAL_SECONDS - (time.monotonic() - started)))


if __name__ == "__main__":
    sys.exit(main())
