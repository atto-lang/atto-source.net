import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { lstatSync, readFileSync } from "node:fs";

const root = new URL("../", import.meta.url);
export const canonicalPath = "stdlib/alloc/path_lexical.atto";
export const lockPath = "vendor/atto-stdlib/lock.json";
export const vendoredPath = "vendor/atto-stdlib/upstream/" + canonicalPath;

function readRegular(path) {
  const url = new URL(path, root);
  const stat = lstatSync(url);
  assert.ok(stat.isFile() && !stat.isSymbolicLink(), "regular pinned source " + path);
  assert.ok(stat.size > 0 && stat.size <= 1_048_576, "bounded pinned source " + path);
  return readFileSync(url);
}

export function readPinnedPath() {
  const lock = JSON.parse(readRegular(lockPath).toString("utf8"));
  const units = lock.units.filter(unit => unit.source === canonicalPath);
  assert.equal(units.length, 1, "unique canonical path lock entry");
  const unit = units[0];
  assert.equal(unit.output, canonicalPath);
  const source = readRegular(vendoredPath);
  const output = readRegular(canonicalPath);
  assert.equal(createHash("sha256").update(source).digest("hex"), unit.source_sha256);
  assert.equal(createHash("sha256").update(output).digest("hex"), unit.output_sha256);
  assert.deepEqual(output, source, "path unit is byte-identical to the pinned source");
  return new TextDecoder("utf-8", { fatal: true }).decode(output);
}

const direct = [
  "is_ascii_letter", "is_separator", "normalized_depth", "is_canonical_relative",
  "normalized_component_start", "normalized_component_length", "normalized_component_scalar",
  "file_name_start", "file_name_length", "extension_start", "file_stem_length",
  "parent_depth", "join_admissible", "is_portable_relative", "is_safe_scalar",
  "component_kind", "advance_relative_depth", "is_windows_drive_prefix",
  "relative_join_budget_admissible", "extension_offset_admissible",
];

function normalized(text) {
  return text.replace(/\s+/g, " ").trim();
}

export function verifyPathForwarders(compatibility, canonical) {
  const text = compatibility.replace(/\/\/[^\n]*/g, "");
  assert.match(text, /\bimport module path as lexical from "atto\.alloc\/path_lexical";/);
  assert.equal([...text.matchAll(/\bimport\b/g)].length, 1, "one canonical import");
  const signatures = new Map([...canonical.matchAll(
    /^  pub fnc (\w+)\(([^)]*)\): (\w+) \{/gm)].map(match => [match[1], match]));
  const wrappers = new Map([...text.matchAll(
    /^  pub fnc (\w+)\(([^)]*)\): (\w+) \{([^{}]*)\}/gm)].map(match => [match[1], match]));
  for (const name of direct) {
    const signature = signatures.get(name);
    const wrapper = wrappers.get(name);
    assert.ok(signature && wrapper, "missing canonical or compatibility export " + name);
    assert.equal(normalized(wrapper[2]), normalized(signature[2]), name + " parameters");
    assert.equal(wrapper[3], signature[3], name + " return type");
    const args = signature[2].split(",").map(arg => arg.trim().split(/\s+/).at(-1));
    assert.equal(normalized(wrapper[4]), "return lexical." + name + "(" + args.join(", ") + ");",
      name + " must forward to canonical source");
  }
  for (const [name, target, type] of [
    ["normalized_windows_depth", "normalized_depth", "int"],
    ["is_canonical_windows_relative", "is_canonical_relative", "bool"],
  ]) {
    const wrapper = wrappers.get(name);
    assert.ok(wrapper, "missing Windows compatibility export " + name);
    assert.equal(normalized(wrapper[2]), "String value");
    assert.equal(wrapper[3], type);
    assert.equal(normalized(wrapper[4]), "return lexical." + target + "(value, true);");
  }
}
