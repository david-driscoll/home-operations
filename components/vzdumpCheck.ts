/**
 * The daily "is there a recent backup?" check behind components/vzdumpJob.ts.
 * Pure, so `node --test` covers it.
 */

export const VZDUMP_CHECK_DIR = "/usr/local/lib/vzdump-check";

export interface VzdumpCheckArgs {
  name: string;
  vmId: number;
  dumpDir: string;
  maxAgeDays: number;
  uptimeUrl: string;
  /** Gatus external-endpoint key, used as its token too (`toGatusKey`). */
  token: string;
}

/** Refuses anything that would need quoting inside the script or a unit name. */
function plain(value: string, what: string): string {
  if (!/^[A-Za-z0-9_./:-]+$/.test(value)) throw new Error(`vzdump check: unsupported characters in ${what}: ${value}`);
  return value;
}

export function renderVzdumpCheckScript(args: VzdumpCheckArgs): string {
  const dumpDir = plain(args.dumpDir, "dumpDir");
  const uptimeUrl = plain(args.uptimeUrl, "uptimeUrl");
  const token = plain(args.token, "token");
  return `#!/bin/bash
# Rendered by components/vzdumpCheck.ts (Pulumi). Edits on the host are overwritten.
# Reports to Gatus whether guest ${args.vmId} has a finished backup newer than ${args.maxAgeDays} days.
set -uo pipefail

report() {
  curl -sS -o /dev/null -m 15 --retry 3 --retry-all-errors -X POST -G \\
    -H "Authorization: Bearer ${token}" \\
    --data-urlencode "success=$1" --data-urlencode "error=$2" \\
    "${uptimeUrl}/api/v1/endpoints/${token}/external" \\
    || echo "vzdump-check: could not reach Gatus" >&2
}

fail() {
  echo "vzdump-check: $1" >&2
  report false "$1"
  exit 1
}

# The storage is a hard NFS mount, which blocks for as long as its server is away.
list=$(timeout -k 5 60 find "${dumpDir}" -maxdepth 1 -type f -name 'vzdump-lxc-${args.vmId}-*.tar.zst' -printf '%T@ %f\\n') \\
  || fail "backup storage cannot be read"
newest=$(sort -n <<<"$list" | tail -n 1)
[ -n "$newest" ] || fail "no backup found"

written=\${newest%%.*}
age_days=$(( ($(date +%s) - written) / 86400 ))
[ "$age_days" -lt ${args.maxAgeDays} ] || fail "newest backup is $age_days days old"

echo "vzdump-check: \${newest#* } is $age_days days old"
report true ""
`;
}

export function renderVzdumpCheck(args: VzdumpCheckArgs): { install: string; uninstall: string } {
  if (!Number.isInteger(args.vmId) || !Number.isInteger(args.maxAgeDays)) throw new Error("vzdump check: vmId and maxAgeDays must be whole numbers");
  const unit = `vzdump-check-${plain(args.name, "name")}`;
  const script = `${VZDUMP_CHECK_DIR}/${args.name}.sh`;
  const units = "/etc/systemd/system";
  return {
    install: `set -eu
mkdir -p ${VZDUMP_CHECK_DIR}
cat > ${script} <<'VZDUMP_CHECK_EOF'
${renderVzdumpCheckScript(args)}VZDUMP_CHECK_EOF
chmod 0755 ${script}
cat > ${units}/${unit}.service <<'VZDUMP_CHECK_EOF'
# Rendered by components/vzdumpCheck.ts (Pulumi). Edits on the host are overwritten.
[Unit]
Description=Check that ${args.name} has a recent Proxmox backup
Wants=network-online.target
After=network-online.target

[Service]
Type=oneshot
ExecStart=${script}
TimeoutStartSec=5min
VZDUMP_CHECK_EOF
cat > ${units}/${unit}.timer <<'VZDUMP_CHECK_EOF'
# Rendered by components/vzdumpCheck.ts (Pulumi). Edits on the host are overwritten.
[Unit]
Description=Daily check that ${args.name} has a recent Proxmox backup

[Timer]
OnCalendar=*-*-* 09:00
Persistent=true

[Install]
WantedBy=timers.target
VZDUMP_CHECK_EOF
systemctl daemon-reload
systemctl enable --now ${unit}.timer
systemctl start --no-block ${unit}.service
`,
    uninstall: `systemctl disable --now ${unit}.timer 2>/dev/null || true
rm -f ${script} ${units}/${unit}.service ${units}/${unit}.timer
rmdir ${VZDUMP_CHECK_DIR} 2>/dev/null || true
systemctl daemon-reload
`,
  };
}
