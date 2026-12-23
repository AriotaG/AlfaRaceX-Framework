# Evidence registers

Public, non-confidential registers. No dumps, backups, OEM documents or
correspondence belong in this folder.

- `FEATURE_PARITY.csv`: one row per function, with evidence class, risk, behavior
  with `ARX_SAFE_BENCH_START`, and required test.
- `OPEN_QUESTIONS.csv`: open questions. Q01–Q13 come from the private Project Memory
  Rev. 0.3, which was not available on 2026-12-23. Only Q02 could be reconstructed,
  from the operating prompt; the others are placeholders. QNxx are new questions
  from the 2026-12-18/23 audits.

**Reconstruction status:** both files were reconstructed on 2026-12-23 from source
code, `FUNCTION_AUDIT.md`, `FEATURE_MATRIX.md` and the review of the
`main...audit/functional-validation-2026-09-26` diff. They are not a copy of the
originals cited by the Project Memory.

The `required_test` column is a proposal: `BENCH` = bench validation (H01–H05),
`VEH-PASSIVE` = vehicle receive-only, `VEH-ACTIVE` = one function at a time with the
vehicle stationary or in a closed private area, never on a public road.

Evidence classes follow the Project Memory: `CONFIRMED_ON_HARDWARE`,
`CONFIRMED_ON_VEHICLE`, `CONFIRMED_FROM_BACCABLE_BACKUP`, `CONFIRMED_FROM_SOURCE_CODE`,
`CONFIRMED_BY_SOFTWARE_TEST`, `STRONG_INFERENCE`, `PARTIAL`, `UNVERIFIED`,
`CONFLICTING_EVIDENCE`, `NEEDS_HARDWARE_TEST`, `NEEDS_VEHICLE_TEST`.
To date, no row is `CONFIRMED_ON_HARDWARE` or `CONFIRMED_ON_VEHICLE`.
