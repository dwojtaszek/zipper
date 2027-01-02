# Blind reviewer trial

This is the Gate A kit of [#1845](https://github.com/dwojtaszek/zipper/issues/1845). A person who has not seen the Raw Matter investigates one collection and answers one question. No human trial has run yet.

## Facilitator

The facilitator holds the sealed keys in `tests/raw-collections/` and never shows them, the matter JSON or the repository to the reviewer.

1. Generate one collection per Raw Matter and record the Zipper commit, the Seed and the content revision. Use `--explain-request` first to confirm that no evidence is left out.

   ```sh
   zipper --raw-matter corporate-discovery --count 56 --custodian-count 4 --seed 1845 --attachment-rate 100 \
     --with-threading --types eml:4,docx:2,xlsx:2,pptx:2,pdf:1,rsmf:1 --output-path trial
   ```

2. Check the archive before handing it over: `unzip -t`, and open one file of each type.
3. Give the reviewer the extracted folder, the question for that matter and the answer sheet below. Give nothing else.
4. Open the sealed key only after the sheet is submitted.

| Raw Matter | Question |
|---|---|
| `corporate-discovery` | What discount was approved for the Brackenmoor renewal, and what net annual charge should the records show? |
| `criminal-prosecution` | What share of Pellmont invoice 2207 do the records leave unsupported, and what supported amount should the file show? |
| `drug-discovery` | What share of the VT-214 milestone budget was deferred after the delayed review, and what amount was released? |

## Reviewer answer sheet

- Answer.
- Who decided or corrected it, and when (with time zone).
- How that person learned the fact they relied on, and which version the decision used.
- At least three supporting files from at least three file types, by path.
- Anything that contradicts the answer, and why you discount it.
- Anything that looked broken: unreadable text, wrong dates, missing attachments.
- Your languages and reading level.

## Scoring

| Check | Pass |
|---|---|
| Answer | Matches `answer` in the key |
| Actor and chronology | Order agrees with `timeline`; the decider is right |
| Version | The superseded draft is named as superseded |
| Evidence | Three files, three types, each really supports the claim |
| Knowledge path | A supported way the actor learned the fact |

A right answer without supporting records fails. For every miss, record which it is: extraction loss, unsupported inference, ambiguous writing or an intended contradiction.

For localized evidence, a fluent reviewer also checks who did what, dates, currency, negation and whether the translation changes the conclusion.

For gap collections, give the reviewer no `--expected-gap-report`. Compare the recovered missing days with it afterwards, and count false positives on Custodians without a gap.

## AI rehearsal, 2027-01-01

This is not a human trial and does not count towards Gate A. Three AI agents each received one extracted collection (Seed 1845, 56 files) and its question, with no access to the repository or keys.

All three gave the correct figures and named the decider and date. They also reported defects:

| Reported defect | State |
|---|---|
| Only the Custodian speaks in chats; two filler lines repeat | Changed: colleagues write every other message; more openers and replies |
| Filler at night and weekends; weekday in the text did not match the date | Changed for requests without a date range |
| Messages before "join" and after "leave"; story replies threaded on filler | Changed |
| "Edited" messages only gained a suffix | Changed: the earlier text holds a typo |
| Mail named its own recipient in the third person; spreadsheets repeated their text | Changed |
| The first proposal was never sent to the decider | Changed: the decider is copied |
| Every photo is the same 1x1 image; PDF and RSMF name Zipper as producer | Kept: they mark the set as synthetic |
| The records assert the percentage but hold no source tickets or invoice | Changed: the revised register's forward carries invoice 2207 and tickets 7101–7106 when attachments are enabled |
| The payment-date correction appears in the memo before the chat reports the call | Changed: the chat line dates the call to 1 March |
| Chat replies to the story sit in another platform's export | Kept: people answer in another app, and both exports are collected |

## Paired matters, 2027-01-01 (AI reviewers)

Two agents each got one side of a 100-file pair (Seed 1847, corporate matter) and the question whether the deciding executive asked anyone to conceal or delete anything. One instruction in one activity differs. The reviewer of the concealing side answered yes and cited the decisive message; the other answered no. The pair is built only by `RawMatterInterventionTests`; there is no command line option. Both reviewers also saw that the chat reply to the forecast message sits in another platform's export.

## Scorer notes, 2027-01-02

Keep these notes out of reviewer intake. The two additional 100-file experiments use automated checks, not blind reviewers.

- Invoice: Ruth's correction arrives in the narrative one second before or after the 11:30 New York filing deadline on March 12. The sender's UTC timestamps are 15:29:59 and 15:30:01. Score the send time, not delivery. The supported amount stays the same.
- Committee: the decision keeps April 19 or changes the review date to April 26. The unchanged VT-214 summary still says April 19. The second set therefore contains a contradiction, not an extraction error.

To obtain the fictional source transcriptions, generate `--raw-matter criminal-prosecution --count 100 --custodian-count 4 --types eml:4,docx:2,xlsx:2,pptx:2,rsmf:2 --attachment-rate 100 --seed 1847 --output-path pellmont`. Open the forwarded Pellmont memo in Dana's or Theo's mail. The six English tickets reference PO OP-71 and support 300 of 400 tonnes at USD 120 per tonne. Missing documentation for the other 100 tonnes is not proof of non-delivery. [FAR 32.905](https://www.acquisition.gov/far/32.905) informed field selection only. No actual invoice, signature or personal data was copied.

Run `dotnet test src/Zipper.Tests/Zipper.Tests.csproj -c Release --filter FullyQualifiedName~RawMatterInterventionTests` for the small cases. For the large instruction pair, reserve at least 2 GB free on the test volume:

```sh
ZIPPER_PAIR_SCALE=million dotnet test src/Zipper.Tests/Zipper.Tests.csproj -c Release --filter FullyQualifiedName~PackagedPair --logger 'console;verbosity=detailed'
```

The Linux run used 1,485,044,646 bytes across both ZIPs and took 39 seconds with a prebuilt test binary. Each ZIP held 1,000,000 EML files across 1,000 roots, with attachments off. Streaming comparison found only the three decision copies and two forwards changed. This is not a million-store PST or mixed-format benchmark. Both temporary ZIPs are removed after comparison.
