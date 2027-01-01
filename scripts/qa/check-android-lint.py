"""Verify the three reports, even if a future Gradle configuration tolerates warnings."""

from pathlib import Path
from xml.etree import ElementTree

reports = Path(__file__).resolve().parents[2] / "apps/android/app/build/reports"
for variant in ("debug", "validation", "release"):
    report = reports / f"lint-results-{variant}.xml"
    root = ElementTree.parse(report).getroot()
    if root.tag != "issues":
        raise SystemExit(f"Unexpected Android Lint report format in {report.name}")
    findings = [issue for issue in root.findall("issue")
                if issue.get("severity") not in {"Information", "Ignore"}]
    if findings:
        for issue in findings:
            print(f"{variant} {issue.get('severity')} {issue.get('id')}")
        raise SystemExit(f"Android Lint failed for {variant} with {len(findings)} findings")
    print(f"Android Lint {variant} passed with no errors or warnings")
