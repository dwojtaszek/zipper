"""Fixture Git identity and config isolation for the runner test repositories.

The runner suites create throwaway repositories and commit in them. A CI runner
has no global Git identity, so those commits fail with
"Author identity unknown" — which is what reddened main CI for 15 hours
(run 38032960810, fixed by #1173 with a workflow-level `git config`). Conversely,
developer hosts and cloud VMs with global `commit.gpgsign = true` try to sign
every throwaway fixture commit through an external helper, slowing the suite
by orders of magnitude and tripping timing-sensitive liveness tests.

Setting identity and null global/system config in the test process environment
makes every fixture repository hermetic on every machine and OS without
touching real host configuration.
"""

import os

_FIXTURE_IDENTITY = ("zipper-runner-test", "zipper-runner-test@example.invalid")

os.environ["GIT_AUTHOR_NAME"], os.environ["GIT_AUTHOR_EMAIL"] = _FIXTURE_IDENTITY
os.environ["GIT_COMMITTER_NAME"], os.environ["GIT_COMMITTER_EMAIL"] = _FIXTURE_IDENTITY
os.environ["GIT_CONFIG_NOSYSTEM"] = "1"
os.environ["GIT_CONFIG_GLOBAL"] = os.devnull
