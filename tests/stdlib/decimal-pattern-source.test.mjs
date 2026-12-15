// Source-derived reference model, not an Atto compiler or guest test.
import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

const source = readFileSync(new URL("../../stdlib/decimal.ores", import.meta.url), "utf8");

function verify(source) {
  const compact = s => s.replace(/\/\/[^\n]*/g, "").replace(/\s+/g, "");
  const block = (start, end) => {
    const a = source.indexOf(start), b = source.indexOf(end, a);
    assert.ok(a >= 0 && b > a, start);
    return source.slice(a,b);
  };
  const mapping = block("fnc decode_rounding(", "pub define class DecimalContext");
  const entries = [...mapping.matchAll(/on "([A-Z_]+)" -> RoundingMode\.(\w+),/g)];
  const expected = ["HALF_EVEN","HALF_UP","HALF_DOWN","UP","DOWN","CEILING","FLOOR","UNNECESSARY"];
  assert.equal(entries.length, expected.length);
  const decode = new Map(entries.map(m => [m[1],m[2]]));
  assert.deepEqual([...decode.keys()].sort(), [...expected].sort());
  assert.equal(new Set(decode.values()).size, expected.length);
  assert.ok(mapping.includes("on _ -> RoundingMode.Invalid"));
  const variants = block("define enum RoundingMode {", "fnc decode_rounding(").match(/\{([^}]+)\}/)[1].split(",").map(s => s.trim());
  assert.deepEqual([...variants].sort(), [...decode.values(),"Invalid"].sort());
  const validation = block("pub constructor(int precision", "self.precision = precision;");
  assert.ok(compact(validation).includes('domatchdecode_rounding(rounding)overonInvalid->{throw!newError("decimal:unsupportedroundingmode");}on_->{}end'));
  const dispatch = block("val bool increment = match<bool>", "if !increment;");
  assert.deepEqual([...dispatch.matchAll(/\bon (\w+) ->/g)].map(m=>m[1]).sort(), [...variants].sort());
  assert.ok(!/\bon _\b/.test(dispatch));
  const rules = new Map([...dispatch.matchAll(/\bon (\w+) -> ([\s\S]*?)(?=\n\s*(?:on \w+ ->|\/\/ Directed|end;))/g)].map(m => [m[1],compact(m[2]).replace(/,$/,"")]));
  const half = compact(block("fnc half_increment(", "fnc rounded_quotient("));
  assert.ok(half.includes("bigint_math.mul(&remainder,&two)"));
  assert.ok(half.includes("bigint_math.compare(&doubled_remainder,&denominator)"));
  assert.ok(half.includes("returnhalfway>0||(halfway==0&&increment_on_tie);"));
  const quotient = block("fnc rounded_quotient(", "// Context-aware significant-digit division.");
  assert.ok(compact(quotient).includes("ifdivision.remainder.signum()==0;dovalBigIntValuezero=bigint_math.from_int(0);returnbigint_math.add(&division.quotient,&zero);fi"));
  function model(mode,q,r,d,negative) {
    const rule = rules.get(decode.get(mode) ?? "Invalid");
    if (r === 0n) return q;
    let increment;
    switch (rule) {
      case "true": increment = true; break;
      case "false": increment = false; break;
      case "!negative_result": increment = !negative; break;
      case "negative_result": increment = negative; break;
      case "half_increment(&division.remainder,&denominator,true)": increment = 2n*r >= d; break;
      case "half_increment(&division.remainder,&denominator,false)": increment = 2n*r > d; break;
      case "half_increment(&division.remainder,&denominator,division.quotient.signum()!=0&&(division.quotient.limb_at(0)&1)!=0)": increment = 2n*r > d || (2n*r === d && q%2n===1n); break;
      case '{throw!newError("decimal:roundingrequiredunderUNNECESSARYcontext");}': return "throw";
      case '{raise!newError("decimal:internalunsupportedroundingmode");}': return "raise";
      default: throw Error("unrecognized source dispatch: " + rule);
    }
    return q + (increment ? 1n : 0n);
  }
  // Independent distance-based oracle: choose between adjacent integers.
  function oracle(mode,q,r,d,negative) {
    if (!r) return q;
    const lo = q, hi = q+1n;
    if (mode === "UNNECESSARY") return "throw";
    if (mode === "UP") return hi;
    if (mode === "DOWN") return lo;
    if (mode === "CEILING") return negative ? lo : hi;
    if (mode === "FLOOR") return negative ? hi : lo;
    const distLo = r, distHi = d-r;
    if (distLo < distHi) return lo;
    if (distHi < distLo) return hi;
    if (mode === "HALF_UP") return hi;
    if (mode === "HALF_DOWN") return lo;
    return lo % 2n === 0n ? lo : hi;
  }
  let cases = 0;
  for (const mode of expected)
    for (let d=1n;d<=32n;d++)
      for (let r=0n;r<d;r++)
        for (const q of [0n,1n,2n,3n,65535n,65536n,65537n])
          for (const negative of [false,true]) {
            assert.equal(model(mode,q,r,d,negative),oracle(mode,q,r,d,negative), [mode,q,r,d,negative].join("/"));
            cases++;
          }
  for (const invalid of ["", "half_even", "HALF_EVEN ", " HALF_EVEN", "HALF_EVEN\u0000", "UNKNOWN", "ＵＰ"]) {
    assert.equal(decode.get(invalid),undefined);
    assert.equal(model(invalid,1n,1n,3n,false),"raise");
  }
  return cases;
}

test("rounding source mapping, exhaustive dispatch and bounded exact oracle", () => {
  assert.equal(verify(source), 59136);
});
test("reject missing/aliased modes, inverted directions, changed ties and lost fallback", () => {
  const mutants = [
    source.replace('on "HALF_UP" -> RoundingMode.HalfUp,',''),
    source.replace('on "HALF_UP" -> RoundingMode.HalfUp,','on "HALF_UP" -> RoundingMode.HalfDown,'),
    source.replace("on Ceiling -> !negative_result,","on Ceiling -> negative_result,"),
    source.replace("on HalfUp -> half_increment(&division.remainder, &denominator, true),","on HalfUp -> half_increment(&division.remainder, &denominator, false),"),
    source.replace("halfway == 0 && increment_on_tie","halfway == 0 && !increment_on_tie"),
    source.replace("on _ -> RoundingMode.Invalid","on _ -> RoundingMode.Up"),
    source.replace("on Invalid -> {\n        raise!","on Invalid -> {\n        throw!"),
  ];
  for (const mutant of mutants) {
    assert.notEqual(mutant,source);
    assert.throws(() => verify(mutant));
  }
});
