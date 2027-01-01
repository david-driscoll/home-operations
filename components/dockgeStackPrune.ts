/**
 * Removing the containers of a Dockge stack that left the program.
 *
 * A delete script cannot do this. Pulumi runs the same stored script when a
 * resource is removed, replaced or renamed, so the script cannot tell them
 * apart. Removal is decided from the desired state instead: each apply hands
 * the host the full list of stacks the program declares, and the host removes
 * the projects that an earlier apply listed and this one does not. A stack
 * that is still declared is never touched, whatever happens to its resources.
 */

/** What Compose accepts as a project name without rewriting it. */
const COMPOSE_PROJECT_NAME = /^[a-z0-9][a-z0-9_-]*$/;

/**
 * POSIX shell that removes the containers and networks of every project named
 * in `recordPath` and absent from `stackNames`, then rewrites `recordPath`.
 * Projects that were never recorded, such as hand-made ones, are left alone.
 * Volumes and bind-mounted data are kept. The record is written last, so a
 * failed removal is retried by the next apply.
 */
export function pruneRemovedStacksScript(recordPath: string, stackNames: readonly string[]) {
  // Compose rewrites a directory name it does not accept, and the label filter
  // below would then miss the project without saying so.
  const invalid = stackNames.filter(name => !COMPOSE_PROJECT_NAME.test(name));
  if (invalid.length > 0) {
    throw new Error(`Docker stack directories must be valid Compose project names: ${invalid.join(", ")}`);
  }
  // Sorted, so the script changes only when the set of stacks does.
  const keep = [...new Set(stackNames)].sort().join(" ");

  return `set -eu
record='${recordPath}'
keep='${keep}'
if [ -z "$keep" ]; then
  echo "refusing to prune: the program declares no stacks on this host" >&2
  exit 1
fi
if [ -f "$record" ]; then
  for stack in $(cat "$record"); do
    case " $keep " in *" $stack "*) continue ;; esac
    echo "$stack: removed from the program, removing its containers and networks"
    ids=$(docker ps -aq --filter "label=com.docker.compose.project=$stack")
    if [ -n "$ids" ]; then docker rm -f $ids; fi
    nets=$(docker network ls -q --filter "label=com.docker.compose.project=$stack")
    if [ -n "$nets" ]; then docker network rm $nets || true; fi
  done
fi
mkdir -p "$(dirname "$record")"
printf '%s\\n' $keep > "$record.tmp"
mv "$record.tmp" "$record"
`;
}
