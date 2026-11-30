import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

test('only Escape inside an open provider menu cancels the browser default and still reaches Blazor', () => {
    const listeners = [];
    class Element {
        constructor(picker) { this.picker = picker; }
        closest(selector) { assert.equal(selector, '.provider-picker'); return this.picker; }
    }
    const document = { addEventListener: (...args) => listeners.push(args) };
    vm.runInNewContext(readFileSync(new URL('../SwarmCode.App/wwwroot/js/swarmcode.js', import.meta.url), 'utf8'),
        { window: {}, document, Element });
    const [name, keydown, capture] = listeners.find(([name]) => name === 'keydown');
    assert.equal(name, 'keydown');
    assert.equal(capture, true);
    const picker = open => ({ querySelector: selector => {
        assert.equal(selector, '.provider-picker__toggle[aria-expanded="true"]');
        return open ? {} : null;
    } });
    for (const [key, target, expected] of [
        ['Escape', new Element(picker(true)), true],
        ['Escape', new Element(picker(false)), false],
        ['Escape', new Element(null), false],
        ['Escape', {}, false],
        ['Enter', new Element(picker(true)), false],
        ['Tab', new Element(picker(true)), false],
    ]) {
        let prevented = false;
        keydown({ key, target, preventDefault: () => prevented = true,
            stopPropagation: () => assert.fail('The renderer must receive the key event') });
        assert.equal(prevented, expected);
    }
});

test('task-preview input keys bypass the global task shortcuts', () => {
    const listeners = [];
    const calls = [];
    const document = { addEventListener: (...args) => listeners.push(args) };
    const window = {};
    vm.runInNewContext(readFileSync(new URL('../SwarmCode.App/wwwroot/js/swarmcode.js', import.meta.url), 'utf8'), { window, document });
    window.swarmcode.registerShortcuts({ invokeMethodAsync: (...args) => calls.push(args) });
    const [, shortcut] = listeners.findLast(([name]) => name === 'keydown');
    const previewControl = { closest: selector => { assert.equal(selector, '[data-preview-input]'); return {}; } };
    for (const key of ['Enter', 'n', ',']) {
        shortcut({ key, target: previewControl, ctrlKey: true, preventDefault: () => assert.fail('Preview keeps the key') });
    }
    assert.deepEqual(calls, []);
    let prevented = false;
    shortcut({ key: 'n', target: { closest: () => null }, ctrlKey: true, preventDefault: () => prevented = true });
    assert.equal(prevented, true);
    assert.deepEqual(calls, [['OnShortcut', 'new-session']]);
});
