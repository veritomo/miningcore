# Security Policy

## Supported Versions

Only the latest state of the `master` branch is supported with security fixes.

| Branch / Version | Supported |
| --- | --- |
| `master` | Yes |
| Older snapshots / upstream commits | No |

---

## Reporting a Vulnerability

This repository uses **GitHub Private Vulnerability Reporting**.

**Do not** disclose potential vulnerabilities in public issues, pull requests, or discussions.

1. Go to the repository's **Security** tab → **Advisories** → **Report a vulnerability** (`https://github.com/veritomo/miningcore/security/advisories/new`).
2. Provide a clear, specific report including:
   - Affected component/file (e.g., Stratum parser, REST/Admin API, payout handler, SQL query, RPC client)
   - Concrete reproduction steps or proof of concept
   - Realistic security impact under supported deployment assumptions (Linux host, PostgreSQL, firewalled coin daemons, localhost-restricted `/api/admin` and `/metrics`)

### Report Quality Policy

Low-effort automated scanner output, generic theoretical reports, or unverified security advisories without reproducible proof of real impact will be closed as invalid.

---

## Built-In GitHub Security Controls

This repository relies on GitHub's native security tooling:
- **Private Vulnerability Reporting** for coordinated disclosure
- **Dependabot Alerts & Security Updates** for NuGet/workflow dependency advisories
- **Secret Scanning & Push Protection** to block accidental credential commits
