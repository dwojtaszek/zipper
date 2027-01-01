"""Independent March 2024 EML acceptance key. Keep outside evidence deliveries."""

from collections import Counter
from datetime import datetime, timedelta, timezone
from email import policy
from email.parser import BytesParser
from email.utils import parsedate_to_datetime

# Hand-enumerated missing dates, independent of the requested gap expression.
FULL = frozenset(range(1, 31))
RETAINED = frozenset(day for day in FULL if day not in {9, 10, 11, 12, 13, 14})
SPRING = datetime(2024, 3, 10, 7, tzinfo=timezone.utc)


def observation(owner, address, data):
    message = BytesParser(policy=policy.strict).parsebytes(data)
    senders = [a.addr_spec for a in message["From"].addresses]
    recipients = [a.addr_spec for a in message["To"].addresses]
    if address in senders:
        stamp = message["Date"]
        peers = recipients
    elif address in recipients and message["Received"]:
        # The top-most hop records final delivery, even across midnight.
        stamp = message["Received"].rsplit(";", 1)[-1]
        peers = senders
    else:
        raise ValueError(f"owner {owner}: cannot establish delivery or direction")
    instant = parsedate_to_datetime(str(stamp))
    if instant.tzinfo is None:
        raise ValueError(f"owner {owner}: missing UTC offset")
    offset = timedelta(hours=-5 if instant < SPRING else -4)
    local = instant.astimezone(timezone(offset))
    if (local.year, local.month) != (2024, 3) or local.day not in FULL:
        raise ValueError(f"owner {owner}: outside March fixture {local.date()}")
    return local.day, peers


def check(addresses, messages, predicted, *, treatment):
    """Compare (owner, day) report entries to native (owner, EML bytes) copies."""
    expected = {
        (owner, day)
        for owner in (1, 2, 3)
        for day in (RETAINED if treatment and owner == 1 else FULL)
    }
    observed = set()
    counts = Counter()
    witness = False
    for owner, data in messages:
        day, peers = observation(owner, addresses[owner], data)
        counts[owner] += 1
        observed.add((owner, day))
        if owner == 2 and day not in RETAINED and addresses[1] in peers:
            witness = True

    errors = []
    for source, actual in (("report", set(predicted)), ("evidence", observed)):
        if actual != expected:
            errors.append(
                f"{source} missing {sorted(expected - actual)} extra {sorted(actual - expected)}"
            )
    if counts != {1: 100, 2: 100, 3: 100}:
        errors.append(f"incorrect EML counts {counts}")
    if not witness:
        errors.append("missing owner 2 counterpart")
    if errors:
        raise ValueError("; ".join(errors))


def check_pair(addresses, baseline, treatment):
    """Check both calendars and byte stability for the unchanged owners."""
    controls = []
    for case, (messages, predicted) in enumerate((baseline, treatment)):
        copies = list(messages)
        check(addresses, copies, predicted, treatment=bool(case))
        controls.append(Counter((owner, data) for owner, data in copies if owner != 1))
    if controls[0] != controls[1]:
        raise ValueError("control mailbox changed between baseline and treatment")
