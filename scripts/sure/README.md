# Sure scripts

Scripts run inside the `sure-web` pod (`equestria` namespace) with `bin/rails runner`,
so they go through Sure's own models rather than raw SQL.

## recalc-card-bills.rb

Keeps the credit-card and pay-over-time bills paid from Coastal Checking in step with
what was actually paid. Each bill is a manual `RecurringTransaction` tagged with
`matcher_hints.managed_key`.

The list of bills, and how each one's payments are found, is not in the script. It's
the SOPS-encrypted Secret `sure-card-bills`
([`kubernetes/apps/equestria/home/sure/card-bills.sops.yaml`](../../kubernetes/apps/equestria/home/sure/card-bills.sops.yaml)),
which the Sure pods receive as the `SURE_CARD_BILLS` env var. Its field reference is
at the top of that file. To add a bill, run `sops` on the file, add an entry, merge,
and once the pods have restarted run `MODE=ensure`. Never change an existing `key`:
the bill it names would be orphaned and a duplicate created.

| Mode | What it does |
| --- | --- |
| `MODE=ensure` | Creates any bill in `BILLS` that doesn't exist yet, priced from its latest payment in the last 120 days. Safe to re-run. |
| `MODE=recalc` (default) | For each bill with a payment in the last 14 days, sets the amount and day from the latest one. Bills with no payment in the window are left as they are. |
| `DRY_RUN=1` | Reports, writes nothing. |

The last line of output is `RESULT_JSON: {...}`.

### Schedule

A Paseo schedule, **Sure card bills recalculation**, fires every Friday at 18:00
America/New_York. Its agent exits unless the day is a whole number of 14-day steps
from Friday 2026-12-25, so the effective cadence is every other Friday, the evening
after payday. It copies this file into the pod and runs `MODE=recalc`. Every run
ends with a push notification.

### Running it by hand

The pod name changes on every rollout, so look it up by label
(`app.kubernetes.io/instance=sure,app.kubernetes.io/component=web`). Then:

```sh
gzip -9c scripts/sure/recalc-card-bills.rb | base64 -w0   # paste into the exec below
# in the pod:
echo '<base64>' | base64 -d | gunzip > /tmp/recalc-card-bills.rb
cd /rails && MODE=recalc DRY_RUN=1 bin/rails runner /tmp/recalc-card-bills.rb
```

`bin/rails runner` takes about 20 seconds to boot, and toolport's exec gives up at
about 30. Through toolport, start it with `nohup … > /tmp/x.log 2>&1 &` and read the
log afterwards.
