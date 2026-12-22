# frozen_string_literal: true

# Keeps Sure's credit-card and pay-over-time bills on Coastal Checking in step
# with what was actually paid.
#
# Run it inside a sure-web pod, through Rails, so Sure's own model logic
# (DeclaredBill, FrequencyPreset, occurrence regeneration) does the writing:
#
#   MODE=recalc DRY_RUN=1 bin/rails runner /tmp/recalc-card-bills.rb
#
# MODE=ensure  creates any bill in BILLS that does not exist yet, priced from
#              its latest payment in the last ENSURE_LOOKBACK_DAYS. Existing
#              bills are left alone, so it is safe to re-run.
# MODE=recalc  (default) looks at the last RECALC_WINDOW_DAYS. A bill with a
#              payment in that window takes the latest one's amount and day;
#              a bill without one keeps what it has.
# DRY_RUN=1    computes and reports, writes nothing.
#
# The last line of output is `RESULT_JSON: {...}`; Rails' boot noise comes
# before it. The Paseo schedule "Sure card bills recalculation" runs this every
# other Friday and reports that line.
#
# Bills are found by matcher_hints.managed_key, not by name, so renaming one
# in Sure's UI does not orphan it. Account ids are used rather than names so
# that no card number is written here.

require "json"

MODE = ENV.fetch("MODE", "recalc")
DRY_RUN = ENV["DRY_RUN"] == "1"
RECALC_WINDOW_DAYS = Integer(ENV.fetch("RECALC_WINDOW_DAYS", "14"))
ENSURE_LOOKBACK_DAYS = 120
# Rails runs in UTC; a Friday 6pm Eastern run must not count as Saturday.
TODAY = Time.current.in_time_zone("America/New_York").to_date
MANAGED_BY = "scripts/sure/recalc-card-bills.rb"

# Where every bill is paid from (Coastal Checking).
CHECKING_ACCOUNT_ID = "aca36fd3-518c-4833-bbc8-974a1c1c9f70"

# What a payment looks like on a card's own feed. Cashback credits and
# interest are negative too, hence the name filter.
CARD_PAYMENT_NAME = /AUTOPAY PYMT|MOBILE PYMT|PAYMENT - THANK YOU|AUTOMATIC PAYMENT/i

# A card-feed payment and its debit in checking post up to a few days apart.
CHECKING_MATCH_DAYS = (-1..3)

# card:  the card account; payments are read from its own feed, and the bill's
#        day is taken from the matching Coastal Checking debit when there is one.
# debit: what that matching debit is called in checking. Without it, a $100
#        payment to one issuer would pick up a $100 payment to another.
# match: a pattern on Coastal Checking debit names, for payees with no feed.
# min/max: an amount band, to split one payee into two bills.
BILLS = [
  { key: "capone-platinum-a", card: "f392d417-0e2a-421b-894f-46e5bdce6344", debit: /capital one/i, autopay: true },
  { key: "capone-quicksilver-a", card: "dece3546-bc76-420a-8a05-da0f7c55a9ba", debit: /capital one/i, autopay: true },
  { key: "capone-quicksilver-b", card: "36b4ccbf-8644-4603-801a-892b2626285e", debit: /capital one/i, autopay: true },
  { key: "capone-quicksilver-c", card: "6b86f17d-bc96-4289-9fcd-b48bb7bf15c0", debit: /capital one/i, autopay: true },
  { key: "capone-platinum-b", card: "fddb0c70-6357-4a8f-94dd-223731810f3b", debit: /capital one/i, autopay: true },
  { key: "capone-quicksilver-d", card: "1b421182-716d-49ae-978e-2755cf5d4bd7", debit: /capital one/i, autopay: false },
  { key: "synchrony-carecredit", card: "233b32b5-8ae3-4c97-b9f0-fbb5679bc098", name: "CareCredit", debit: /synchrony|carecredit/i, autopay: true },
  { key: "synchrony-lowes", card: "cf04f7b9-dc01-44fe-bea1-463566b39521", name: "Lowe's Card", debit: /lowe's home|synchrony/i, autopay: true },
  { key: "synchrony-amazon", card: "a5c3db1b-ed0f-4854-bf94-8831a92a9a03", name: "Amazon Store Card", debit: /amazon store card|amz_storecrd|synchrony/i, autopay: true },
  { key: "synchrony-payboo", card: "8d5ec57d-e3cf-4526-9bfa-74aa7fd0b141", name: "Payboo Card", debit: /payboo|synchrony/i, autopay: true },
  { key: "sunbit", match: /sunbit/i, name: "Sunbit", autopay: true },
  { key: "klarna", match: /klarna/i, name: "Klarna", autopay: true, preset: "biweekly" },
  { key: "affirm", match: /affirm/i, name: "Affirm", autopay: true },
  { key: "paypal", match: /transfer to paypal/i, max: 50, name: "PayPal", autopay: false },
  { key: "paypal-credit", match: /transfer to paypal/i, min: 50, name: "PayPal Credit", autopay: false }
].freeze

Payment = Struct.new(:date, :amount, :checking_name, keyword_init: true)

def checking
  @checking ||= Account.find(CHECKING_ACCOUNT_ID)
end

def family
  checking.family
end

def transactions(account_id, from, to)
  Entry.where(account_id: account_id, entryable_type: "Transaction", excluded: false, date: from..to)
end

# Bank feeds report some payments twice, a day apart: one payment, kept once.
def dedup(payments)
  payments.sort_by(&:date).reverse.each_with_object([]) do |payment, kept|
    next if kept.any? { |k| k.amount == payment.amount && (k.date - payment.date).abs <= 1 }

    kept << payment
  end
end

def payments_for(spec, from, to)
  found = if spec[:card]
    transactions(spec[:card], from, to)
      .where("entries.amount < 0").to_a
      .select { |entry| entry.name.to_s.match?(CARD_PAYMENT_NAME) }
      .map do |entry|
        amount = entry.amount.abs
        debit = transactions(CHECKING_ACCOUNT_ID, entry.date + CHECKING_MATCH_DAYS.first, entry.date + CHECKING_MATCH_DAYS.last)
          .where(amount: amount).order(:date).to_a
          .find { |candidate| candidate.name.to_s.match?(spec[:debit]) }
        Payment.new(date: debit&.date || entry.date, amount: amount, checking_name: debit&.name)
      end
  else
    transactions(CHECKING_ACCOUNT_ID, from, to)
      .where("entries.amount > 0").to_a
      .select { |entry| entry.name.to_s.match?(spec[:match]) }
      .select { |entry| spec[:min].nil? || entry.amount > spec[:min] }
      .select { |entry| spec[:max].nil? || entry.amount <= spec[:max] }
      .map { |entry| Payment.new(date: entry.date, amount: entry.amount, checking_name: entry.name) }
  end

  dedup(found)
end

def bill_name(spec)
  return spec[:name] if spec[:name]

  # "Capital One Quicksilver (NNNN / MMMM)" -> "Capital One Quicksilver NNNN"
  Account.find(spec[:card]).name.sub(/\s*\((\d+).*\)\s*\z/, ' \1')
end

def managed_bill(key)
  family.recurring_transactions
        .where.not(status: "ended")
        .where("matcher_hints->>'managed_key' = ?", key)
        .first
end

def preset(spec)
  spec[:preset] || "monthly"
end

def step(spec)
  preset(spec) == "biweekly" ? 14.days : 1.month
end

def next_due_after(spec, paid_on)
  due = paid_on + step(spec)
  due += step(spec) while due < TODAY
  due
end

def with_alias(hints, checking_name)
  return hints if checking_name.blank?

  hints.merge("name_aliases" => (Array(hints["name_aliases"]) + [ checking_name ]).uniq)
end

def ensure_bill(spec)
  existing = managed_bill(spec[:key])
  return { key: spec[:key], name: existing.name, action: "exists" } if existing

  latest = payments_for(spec, TODAY - ENSURE_LOOKBACK_DAYS, TODAY).first
  return { key: spec[:key], name: bill_name(spec), action: "skipped", reason: "no payment in #{ENSURE_LOOKBACK_DAYS} days" } unless latest

  due = next_due_after(spec, latest.date)
  user = family.users.order(:created_at).first
  bill = RecurringTransaction::DeclaredBill.new(
    family: family,
    user: user,
    attrs: {
      name: bill_name(spec),
      amount: latest.amount.to_s,
      account_id: CHECKING_ACCOUNT_ID,
      frequency_preset: preset(spec),
      first_due_on: due.iso8601,
      autopay: spec[:autopay],
      notes: "Managed by #{MANAGED_BY}: amount and day follow the latest payment."
    }
  ).build
  bill.matcher_hints = with_alias(bill.matcher_hints.to_h, latest.checking_name)
                         .merge("managed_by" => MANAGED_BY, "managed_key" => spec[:key])
  bill.pin_schedule

  result = { key: spec[:key], name: bill.name, action: "created", amount: latest.amount.to_f,
             last_paid_on: latest.date.iso8601, first_due_on: due.iso8601, preset: preset(spec) }
  return result.merge(action: "would_create") if DRY_RUN
  return result.merge(action: "error", errors: bill.errors.full_messages) if bill.errors.any?
  return result.merge(action: "error", errors: bill.errors.full_messages) unless RecurringTransaction::DeclaredBill.save(bill)

  result
end

def recalc_bill(spec)
  bill = managed_bill(spec[:key])
  return { key: spec[:key], name: bill_name(spec), action: "missing" } unless bill

  window_from = TODAY - RECALC_WINDOW_DAYS
  latest = payments_for(spec, window_from, TODAY).first
  base = { key: spec[:key], name: bill.name, amount: bill.amount.to_f }
  return base.merge(action: "unchanged", reason: "no payment since #{window_from.iso8601}") unless latest

  old_amount = bill.amount.to_d
  old_day = bill.expected_day_of_month
  bill.amount = latest.amount

  if preset(spec) == "biweekly"
    on_grid = bill.anchor_date && ((latest.date - bill.anchor_date).to_i % 14).zero?
    unless on_grid
      bill.anchor_date = latest.date
      bill.pin_schedule if RecurringTransaction::FrequencyPreset.apply(bill, preset: "biweekly", weekday: latest.date.wday)
    end
  else
    bill.expected_day_of_month = latest.date.day
    bill.pin_schedule if RecurringTransaction::FrequencyPreset.apply(bill, preset: "monthly", day_of_month: latest.date.day)
  end
  bill.matcher_hints = with_alias(bill.matcher_hints.to_h, latest.checking_name)

  changed = old_amount != latest.amount.to_d || old_day != bill.expected_day_of_month || bill.anchor_date_changed?
  result = base.merge(
    action: changed ? "updated" : "unchanged",
    last_paid_on: latest.date.iso8601,
    old_amount: old_amount.to_f, amount: latest.amount.to_f,
    old_day: old_day, day: bill.expected_day_of_month
  )
  return result.merge(action: changed ? "would_update" : "unchanged") if DRY_RUN || !bill.changed?

  bill.save ? result : result.merge(action: "error", errors: bill.errors.full_messages)
end

results = BILLS.map do |spec|
  MODE == "ensure" ? ensure_bill(spec) : recalc_bill(spec)
rescue StandardError => e
  { key: spec[:key], action: "error", errors: [ "#{e.class}: #{e.message}" ] }
end

puts "RESULT_JSON: " + JSON.generate(
  mode: MODE, dry_run: DRY_RUN, ran_on: TODAY.iso8601,
  window_days: (MODE == "ensure" ? ENSURE_LOOKBACK_DAYS : RECALC_WINDOW_DAYS),
  results: results
)
