const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { stripTypeScriptTypes } = require('node:module');

const frontend = process.argv[2];
if (!frontend) throw new Error('Pass the path to the official TheRun frontend checkout.');
const raceDirectory = path.join(frontend, 'app', '(new-layout)', 'races', '[race]');
const load = (file) => stripTypeScriptTypes(fs.readFileSync(path.join(raceDirectory, file), 'utf8'))
  .replace(/^import\s[\s\S]*?;\r?\n/gm, '')
  .replace(/^export\s+/gm, '');
const sort = Function(`${load('set-race-participant-percentages.ts')}\n${load('sort-race-participants.ts')}\nreturn sortRaceParticipants;`)();
const cases = JSON.parse(fs.readFileSync(path.join(__dirname, 'StandingsFixtures.json'), 'utf8'));
let matches = 0;
for (const fixture of cases) {
  const order = sort(structuredClone(fixture.race)).map((participant) => participant.user);
  assert.deepEqual(order, fixture.officialOrder ?? fixture.order, fixture.name);
  if (fixture.officialOrder) {
    assert.notDeepEqual(order, fixture.order, fixture.name);
    console.log(`Expected ambiguous order (${fixture.name}): TS ${order.join(', ')} / C# ${fixture.order.join(', ')}`);
  } else {
    matches++;
  }
}
console.log(`${matches} of ${cases.length} cases match the C# expectations; remaining differences are explicitly recorded.`);
