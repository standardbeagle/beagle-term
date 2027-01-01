const assert = require('assert');
const cart = require('../src/cart');

const tests = {
  'adds up the cart': () => assert.strictEqual(cart.total([{price: 12, count: 2}, {price: 5, count: 1}]), 29),
  'the last discount wins': () => {
    const codes = [{name: 'HELLO5', active: true}, {name: 'WINTER20', active: true}, {name: 'OLD', active: false}];
    assert.strictEqual(cart.discount(codes).name, 'WINTER20');
  },
};

let failed = 0;
for (const [name, run] of Object.entries(tests)) {
  try {
    run();
    console.log(`  ✓ ${name}`);
  } catch (error) {
    failed++;
    console.log(`  ✗ ${name}\n    ${error.name}: ${error.message}`);
  }
}
console.log(failed ? `\n  ${failed} failed` : `\n  ${Object.keys(tests).length} passed`);
process.exitCode = failed ? 1 : 0;
