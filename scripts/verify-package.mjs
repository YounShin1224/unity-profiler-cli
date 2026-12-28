import fs from "node:fs";
import path from "node:path";

const repoRoot = process.cwd();
const upmRoot = path.join(repoRoot, "upm");
const guids = new Map();
const errors = [];

function walk(dir, inTilde) {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    const rel = path.relative(upmRoot, full);
    const isTilde = inTilde || entry.name.endsWith("~");

    if (entry.isDirectory()) {
      if (!isTilde && !fs.existsSync(`${full}.meta`)) {
        errors.push(`Missing folder .meta: ${rel}`);
      }
      walk(full, isTilde);
      continue;
    }

    if (entry.name.endsWith(".meta")) {
      if (isTilde) {
        errors.push(`Forbidden .meta inside tilde folder: ${rel}`);
      }
      const target = full.slice(0, -5);
      if (!fs.existsSync(target)) {
        errors.push(`Orphan .meta file: ${rel}`);
      }
      const m = fs.readFileSync(full, "utf8").match(/guid:\s*([0-9a-f]{32})/i);
      if (!m) {
        errors.push(`Invalid GUID in .meta: ${rel}`);
      } else {
        const g = m[1].toLowerCase();
        if (guids.has(g)) {
          errors.push(`Duplicate GUID ${g}: ${guids.get(g)} and ${rel}`);
        } else {
          guids.set(g, rel);
        }
      }
    } else if (!isTilde && (entry.name.endsWith(".cs") || entry.name.endsWith(".asmdef"))) {
      if (!fs.existsSync(`${full}.meta`)) {
        errors.push(`Missing asset .meta: ${rel}`);
      }
    }
  }
}

walk(upmRoot, false);

const rootSkill = fs.readFileSync(path.join(repoRoot, "skills", "unity-profiler-cli", "SKILL.md"));
const pkgSkill = fs.readFileSync(path.join(upmRoot, "Skills~", "unity-profiler-cli", "SKILL.md"));
if (!rootSkill.equals(pkgSkill)) {
  errors.push("skills/unity-profiler-cli/SKILL.md and upm/Skills~/unity-profiler-cli/SKILL.md are out of sync");
}

if (errors.length > 0) {
  console.error(errors.join("\n"));
  process.exit(1);
}

console.log(`Package integrity OK (${guids.size} unique GUIDs verified, SKILL.md synced)`);
