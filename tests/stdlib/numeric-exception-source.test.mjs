// Static source contract only; not guest execution or compiler parity.
import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

const expected = {
  "stdlib/decimal.ores": [
    [
      "throw",
      "decimal: precision outside bounded context"
    ],
    [
      "throw",
      "decimal: max_scale outside bounded context"
    ],
    [
      "throw",
      "decimal: unsupported rounding mode"
    ],
    [
      "throw",
      "decimal: signed scale outside bounded domain"
    ],
    [
      "throw",
      "decimal: coefficient exceeds bounded limb policy"
    ],
    [
      "throw",
      "decimal: power-of-ten exponent outside bounded domain"
    ],
    [
      "throw",
      "decimal: target scale cannot discard precision"
    ],
    [
      "throw",
      "decimal: scale alignment exceeds bounded coefficient policy"
    ],
    [
      "throw",
      "decimal: multiplication exceeds bounded signed-scale policy"
    ],
    [
      "throw",
      "decimal: multiplication exceeds bounded coefficient policy"
    ],
    [
      "throw",
      "decimal: gcd exceeds bounded operation policy"
    ],
    [
      "throw",
      "decimal: division by zero"
    ],
    [
      "throw",
      "decimal: exact division exceeds bounded coefficient policy"
    ],
    [
      "throw",
      "decimal: factorization exceeds bounded operation policy"
    ],
    [
      "throw",
      "decimal: factorization exceeds bounded operation policy"
    ],
    [
      "throw",
      "decimal: nonterminating exact division requires context"
    ],
    [
      "throw",
      "decimal: exact quotient exceeds bounded signed-scale policy"
    ],
    [
      "throw",
      "decimal: digit counting exceeds bounded division domain"
    ],
    [
      "throw",
      "decimal: digit counting exceeded bounded precision"
    ],
    [
      "throw",
      "decimal: rounding required under UNNECESSARY context"
    ],
    [
      "raise",
      "decimal: internal unsupported rounding mode"
    ],
    [
      "throw",
      "decimal: division by zero"
    ],
    [
      "throw",
      "decimal: division exceeds bounded coefficient policy"
    ],
    [
      "throw",
      "decimal: required result scale exceeds context bound"
    ]
  ],
  "stdlib/bigint.ores": [
    [
      "throw",
      "bigint: limb count outside bounded domain"
    ],
    [
      "throw",
      "bigint: zero must have sign 0"
    ],
    [
      "throw",
      "bigint: nonzero sign must be -1 or 1"
    ],
    [
      "throw",
      "bigint: limb outside base-2^16 range"
    ],
    [
      "throw",
      "bigint: nonzero value must be canonically trimmed"
    ],
    [
      "throw",
      "bigint: limb index outside canonical value"
    ],
    [
      "throw",
      "bigint: addition exceeds bounded limb policy"
    ],
    [
      "raise",
      "bigint: internal subtraction borrow escaped magnitude"
    ],
    [
      "throw",
      "bigint: multiplication exceeds bounded operation policy"
    ],
    [
      "throw",
      "bigint: multiplication exceeds bounded limb policy"
    ],
    [
      "raise",
      "bigint: canonical nonzero high limb has no set bit"
    ],
    [
      "throw",
      "bigint: negative bit index"
    ],
    [
      "throw",
      "bigint: shift exceeds bounded limb policy"
    ],
    [
      "throw",
      "bigint: division by zero"
    ],
    [
      "throw",
      "bigint: division exceeds bounded 128-limb operation policy"
    ]
  ]
};

function verifySource(source, expected) {
  const fail = message => { throw new Error(message); };
  // The reference libraries use full-line exceptional statements. Ignore
  // comments and string contents when searching for the removed operation.
  const code = source.replace(/"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|\/\/[^\n]*|\/\*[\s\S]*?\*\//g, token => token.startsWith('"') || token.startsWith("'") ? '""' : " ");
  if (/\brt\s+fail\b/.test(code)) fail("invalid rt fail");
  const actual = [...source.matchAll(/^[ \t]*(throw|raise)! new Error\("([^"\n]+)"\);[ \t]*$/gm)].map(m => [m[1],m[2]]);
  if (JSON.stringify(actual) !== JSON.stringify(expected)) fail("exception disposition/message inventory differs");
  if (/(?:throw|raise)! new Error\("(?:decimal: gcd exceeds bounded operation policy|bigint: canonical nonzero high limb has no set bit)"\);\s*return\b/.test(source)) fail("dummy success after terminal error");
}

for (const [path, inventory] of Object.entries(expected)) {
  const source = readFileSync(new URL("../../" + path, import.meta.url), "utf8");
  test(path + " canonical typed exceptional control", () => verifySource(source, inventory));
  test(path + " rejects invalid spellings, wrong disposition, untyped payloads and missing failures", () => {
    const mutants = [
      source.replace(/(?:throw|raise)! new Error\("([^"]+)"\);/, 'rt fail("$1");'),
      source.replace(/throw! new Error/, "raise! new Error"),
      source.replace(/raise! new Error/, "throw! new Error"),
      source.replace(/throw! new Error\("([^"]+)"\);/, 'throw! "$1";'),
      source.replace(/(?:throw|raise)! new Error\("[^"]+"\);/, ""),
    ];
    for (const mutant of mutants) {
      assert.notEqual(mutant, source);
      assert.throws(() => verifySource(mutant, inventory));
    }
  });
}
