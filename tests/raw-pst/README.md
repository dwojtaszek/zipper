# Raw Collection PST feasibility probe

This isolated #1848 experiment uses Meziantou.Framework.Email 1.0.8 (MIT). It adds no dependencies to Zipper. Run from the repository root with the pinned SDK and Python with libpff bindings. For example, on Linux x64:

```sh
dotnet restore tests/raw-pst --locked-mode
dotnet publish tests/raw-pst -c Release -r linux-x64 --self-contained --no-restore
uv run --no-project --with libpff-python==20261030 python tests/raw-pst/verify.py tests/raw-pst/bin/Release/net10.0/linux-x64/publish/RawPst ./pst-inspection
```

Choose a new output directory. For native runs substitute win-x64 (RawPst.exe) or osx-arm64. The Python reader is an external test prerequisite. Record unavailable readers separately.

A sends M1 with a zipped renewal draft. B replies M2. A replies M3 to M2 and M4 to M1. The verifier checks the two stores, independently checks the attachment against the loose draft, rejects two deliberately damaged variants and repeats generation in a fresh directory for byte comparison. The writer uses fixed test conversation indices. This fixture does not establish a general index generator.

Inspect copies of A.pst and B.pst in a desktop client. Record the client version, repair prompts, Inbox/Sent Items counts (1/3 and 3/1), reply tree, Unicode, times and reminder state. Extract both attachments and compare their SHA-256 values with draft.zip. Keep the originals unchanged.

The empty-map diagnostic omits PidLidReminderSet. libpff 20261030 rejects that store with missing name-to-ID class identifiers. The verifier reports that specific failure separately and permits a reader that recovers all fields. Neither outcome certifies desktop compatibility. The wrong-parent and wrong-attachment stores are negative controls only.

## Capacity control

The separate full-A.pst and full-B.pst stores each contain the four known messages plus 496 distinct short delivery receipts, divided equally between inbound and outbound traffic. The verifier consumes each expected receipt ID exactly once and compares the embedded thread to the small pair. Expect Inbox/Sent counts of 249/251 for A and 251/249 for B.

Using SDK 11.0.101 on Linux x64 and the locked writer, each 500-message store occupied 779,264 bytes in both runs. The fixture has one small attachment per store. Re-measure with the actual attachment mix and authored content before setting capacity limits.
