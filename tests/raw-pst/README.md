# Raw Collection PST feasibility probe

This isolated #1848 experiment uses Meziantou.Framework.Email 1.0.8 (MIT). It adds no dependencies to Zipper. Run from the repository root with the pinned SDK and Python with libpff bindings. For example, on Linux x64:

```sh
dotnet restore tests/raw-pst --locked-mode
dotnet publish tests/raw-pst -c Release -r linux-x64 --self-contained --no-restore
uv run --no-project --with libpff-python==20261030 python tests/raw-pst/verify.py tests/raw-pst/bin/Release/net10.0/linux-x64/publish/RawPst ./pst-inspection
```

Choose a new output directory. For native runs substitute win-x64 (RawPst.exe) or osx-arm64. The Python reader is an external test prerequisite. Record unavailable readers separately.

A sends M1 with a zipped renewal draft. B replies M2. A replies M3 to M2 and M4 to M1. The verifier checks the two stores, independently checks the attachment against the loose draft, rejects three deliberately damaged variants and repeats generation in a fresh directory for byte comparison. The writer uses fixed test conversation indices. This fixture does not establish a general index generator.

Inspect copies of A.pst and B.pst in a desktop client. Record the client version, repair prompts, Inbox/Sent Items counts (1/3 and 3/1), reply tree, Unicode, times and reminder state. Extract both attachments and compare their SHA-256 values with draft.zip. Keep the originals unchanged.

The empty-map diagnostic omits PidLidReminderSet. libpff 20261030 rejects that store with missing name-to-ID class identifiers. The verifier reports that specific failure separately and permits a reader that recovers all fields. Neither outcome certifies desktop compatibility. The wrong-parent, wrong-reminder and wrong-attachment stores are negative controls only.

## Capacity control

The separate full-A.pst and full-B.pst stores each contain the four known messages plus 496 distinct short delivery receipts, divided equally between inbound and outbound traffic. The verifier consumes each expected receipt ID exactly once and compares the embedded thread to the small pair. Expect Inbox/Sent counts of 249/251 for A and 251/249 for B.

Using SDK 11.0.101 on Linux x64 and the locked writer, each 500-message store occupied 779,264 bytes in both runs. The fixture has one small attachment per store. Re-measure with the actual attachment mix and authored content before setting capacity limits.

## Batch measurement and reminder state

Append `--batch` to the Python command above and use another new directory.
The published process writes 100 physical stores, alternating the two fixtures.
The timer covers store creation and closing. The process peak working set
includes runtime startup. Python then independently reads every store with
libpff. It resolves PidLidReminderSet through the numeric name map and common
property set GUID, checks the Boolean type and requires false on all four
thread messages. The small negative control enables the reminder on M2 only.

Three Linux x64 runs wrote 77,926,400 bytes each. Times were 2,431, 2,437
and 2,419 ms. Peak working sets were 61,554,688, 61,259,776 and 61,366,272
bytes. Each readback verified 50,000 messages. These are repeated fixtures on
temporary storage, with no compression or desktop client involved.

Single-file bytes with SDK 11.0.101 against the [empty invariant host](../raw-calendar/README.md)
include probe code and exclude PDBs. Only Linux ran natively.

| Target | Published bytes | Added bytes |
|---|---:|---:|
| linux-x64 | 74,745,622 | 1,067,922 |
| win-x64 | 74,656,834 | 1,112,175 |
| osx-arm64 | 80,670,583 | 1,051,699 |

## Alternative writer comparison

The separate [candidate project](../raw-pst-candidates/Program.cs) keeps
dependencies out of both Zipper and the primary probe. It feeds the same
four-message thread to PstBuilder and OneMail. Run with the same Python
reader as above and a new output directory.

```sh
dotnet restore tests/raw-pst-candidates --locked-mode
dotnet publish tests/raw-pst-candidates -c Release -r linux-x64 --self-contained --no-restore
uv run --no-project --with libpff-python==20261030 python tests/raw-pst/verify.py tests/raw-pst-candidates/bin/Release/net10.0/linux-x64/publish/RawPstCandidates ./pst-candidates --candidates
```

Each candidate writes the four-message pair and a 500-message pair with
the same receipts as the capacity control. On Linux x64 the stores occupied
271,360 and 779,264 bytes. Both candidates passed the same libpff folder,
index, reply, body, date, reminder and attachment checks in two runs. All
496 receipts were recovered once per store.

OneMail reproduced exact bytes with fixed store IDs and timestamps. Its
numeric PidLidReminderSet needed a one-byte Boolean in this adapter. A
two-byte value produced a mapping without the property on the read-back
messages. The probe allows OneMail to add required properties and rejects
other writer defects.

PstBuilder's session API produced different bytes for the same inputs. The
verifier compares message properties of the two 500-message stores across
runs. It allows differences only in PR_SEARCH_KEY (0x300B), the only one
observed. It does not compare folder, recipient, attachment or container
bytes, so this does not explain every byte difference or approve a replay
exception.

With no reminder property on any message, libpff read the OneMail store.
OneMail still registers the property name. libpff rejected the PstBuilder
store with missing name-to-ID map entries. Neither alternative has completed
desktop checks. No production writer selection follows from
this comparison.

For a 100-store batch, append `--batch --writer one` or
`--batch --writer builder` and use a new directory. Three Linux x64 runs per
writer each verified 50,000 messages in 77,926,400 bytes. OneMail took
2,521, 2,598 and 2,600 ms with peak working sets of 75,366,400, 75,362,304
and 74,727,424 bytes. PstBuilder took 1,936, 2,027 and 1,949 ms with
55,033,856, 55,472,128 and 54,734,848 bytes. The timer includes building
the message objects.
