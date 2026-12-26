"""Apply the CI severity policy to pip-audit findings using GitHub advisories."""
import json
import subprocess
import sys


def severity(finding):
    ids = [finding["id"], *finding.get("aliases", [])]
    ghsa = next((item for item in ids if item.startswith("GHSA-")), None)
    if ghsa:
        endpoint = f"/advisories/{ghsa}"
    else:
        cve = next((item for item in ids if item.startswith("CVE-")), None)
        if not cve:
            return "unknown"
        endpoint = f"/advisories?ecosystem=pip&cve_id={cve}"
    data = json.loads(subprocess.check_output(["gh", "api", endpoint]))
    if ghsa:
        return data["severity"]
    return data[0]["severity"] if len(data) == 1 else "unknown"


def main():
    audit = subprocess.run(
        [sys.executable, "-m", "pip_audit", "--no-deps", "--disable-pip",
         "--format", "json", "--aliases", "-r", "scripts/requirements-ocr-win-x64.txt"],
        stdout=subprocess.PIPE, check=False,
    )
    if audit.returncode not in (0, 1):
        audit.check_returncode()
    dependencies = json.loads(audit.stdout)["dependencies"]
    if not dependencies:
        raise RuntimeError("Empty pip-audit report")
    failed = False
    found = False
    for package in dependencies:
        if "skip_reason" in package:
            raise RuntimeError(f"Audit incomplete: {package}")
        for finding in package["vulns"]:
            found = True
            level = severity(finding)
            blocking = level in ("high", "critical")
            failed |= blocking
            kind = "error" if blocking else "warning"
            fixes = ", ".join(finding["fix_versions"]) or "none listed"
            print(f"::{kind}::{package['name']} {package['version']} {finding['id']} "
                  f"({level}), fixed versions: {fixes}")
    if audit.returncode and not found:
        raise RuntimeError("pip-audit failed without reporting findings")
    return int(failed)


if __name__ == "__main__":
    sys.exit(main())
