import assert from 'node:assert/strict';
import { afterEach, beforeEach, test } from 'node:test';
import { Composer } from '../../../src/Alcoler.Remote/wwwroot/composer.js';

class Element {
  constructor(tagName = 'div') {
    this.tagName = tagName;
    this.children = [];
    this.listeners = new Map();
    this.attributes = new Map();
    this.style = {};
    this.value = '';
    this.hidden = false;
    this.disabled = false;
    this.classList = { toggle() {} };
  }

  set textContent(value) { this.text = String(value); this.children = []; }
  get textContent() { return (this.text || '') + this.children.map(child => child.textContent).join(''); }
  appendChild(child) { this.children.push(child); }
  append(...children) { this.children.push(...children); }
  querySelectorAll(selector) {
    return this.children.flatMap(child => child.children).filter(node =>
      selector === '.attach-remove' ? node.className === 'attach-remove' : selector.split(',').includes(node.tagName));
  }
  pause() { this.paused = true; }
  load() { this.loaded = true; }
  removeAttribute(name) { delete this[name]; }
  addEventListener(name, listener) { this.listeners.set(name, listener); }
  removeEventListener(name) { this.listeners.delete(name); }
  setAttribute(name, value) { this.attributes.set(name, value); }
  closest() { return null; }
  change(value) { this.value = value; this.listeners.get('change')?.(); }
  click() { this.clicks = (this.clicks || 0) + 1; this.listeners.get('click')?.(); }
}

const originalDocument = globalThis.document;
beforeEach(() => { globalThis.document = { createElement: tag => new Element(tag) }; });
afterEach(() => {
  if (originalDocument === undefined) delete globalThis.document;
  else globalThis.document = originalDocument;
});

function createComposer(options = {}) {
  const elements = new Map([
    '.composer-input', '.composer-send', '.composer-attach', '.composer-file', '.attach-row', '.attach-error', '.attach-upload',
    '.mode-select', '.model-select', '.model-picker', '.model-label',
    '.model-chevron', '.effort-select', '.effort-picker', '.effort-label', '.effort-icon', '.effort-chevron',
  ].map(selector => [selector, new Element()]));
  const composer = new Composer({ querySelector: selector => elements.get(selector) || null }, options);
  composer.setReady(true);
  return { composer, elements };
}

const selection = (providerId, modelId, reasoningLevel, maxOutputTokens = null) => ({
  providerId, modelId, options: { reasoningLevel, maxOutputTokens },
});
const catalog = () => ({
  models: [
    { providerId: 'first', providerLabel: 'First provider', modelId: 'shared', displayName: 'Reasoner', reasoningLevels: ['low', 'high'] },
    { providerId: 'second', providerLabel: 'Second provider', modelId: 'shared', displayName: 'Reasoner', reasoningLevels: ['off', 'medium', 'max'] },
    { providerId: 'first', modelId: 'plain', displayName: '<Plain & fast>', reasoningLevels: [] },
  ],
  defaultSelection: selection('first', 'shared', 'high'),
});

test('catalog populates model and thinking choices using the configured default', () => {
  const { composer, elements } = createComposer();
  composer.setModels(catalog());
  assert.deepEqual(composer.getModelSelection(), selection('first', 'shared', 'high'));
  const models = elements.get('.model-select');
  assert.equal(models.children.length, 3);
  assert.equal(models.children[0].textContent, 'First provider/shared');
  assert.equal(models.children[1].textContent, 'Second provider/shared');
  assert.equal(models.children[2].textContent, 'first/plain');
  assert.equal(models.title, 'First provider/shared');
  assert.equal(elements.get('.model-label').textContent, models.title);
  assert.equal(elements.get('.effort-label').textContent, 'high');
  assert.deepEqual(elements.get('.effort-select').children.map(option => option.textContent), ['low', 'high']);
  assert.equal(models.disabled, false);
  assert.equal(elements.get('.effort-select').value, 'high');
  assert.equal(elements.get('.effort-picker').hidden, false);
});

test('desktop model labels omit generated display names and keep the provider label and raw model ID', () => {
  const { composer, elements } = createComposer();
  const providerId = 'provider-40434f5f6dcb43dc8d12d770e50ad6c5';
  composer.setModels({
    models: [{ providerId, providerLabel: 'ChatGPT', modelId: 'gpt-6.1-sol',
      displayName: `${providerId}:gpt-6.1-sol`, reasoningLevels: ['low', 'medium', 'high', 'max'] }],
    defaultSelection: selection(providerId, 'gpt-6.1-sol', 'max'),
  });
  assert.equal(elements.get('.model-label').textContent, 'ChatGPT/gpt-6.1-sol');
  assert.equal(elements.get('.model-select').children[0].textContent, 'ChatGPT/gpt-6.1-sol');
  assert.equal(elements.get('.model-select').title, 'ChatGPT/gpt-6.1-sol');
  assert.equal(elements.get('.effort-label').textContent, 'max');
  assert.equal(elements.get('.effort-select').children.at(-1).textContent, 'max');
  assert.match(elements.get('.effort-icon').innerHTML, /M12 18V5/);
  assert.match(elements.get('.model-chevron').innerHTML, /m6 9 6 6 6-6/);
  assert.equal(elements.get('.effort-chevron').hidden, false);
});

test('visible model labels stay text-only even when provider and model identifiers contain markup', () => {
  const { composer, elements } = createComposer();
  composer.setModels({ models: [{ providerId: 'p', providerLabel: '<Provider & Co>', modelId: '<model>', reasoningLevels: [] }] });
  assert.equal(elements.get('.model-label').textContent, '<Provider & Co>/<model>');
  assert.equal(elements.get('.model-label').innerHTML, undefined);
  assert.equal(elements.get('.model-select').children[0].textContent, '<Provider & Co>/<model>');
});

test('one reasoning level remains visible without a chevron or a focusable selector', () => {
  const { composer, elements } = createComposer();
  const data = catalog();
  data.models[0].reasoningLevels = ['automatic'];
  composer.setModels(data);
  assert.equal(elements.get('.effort-picker').hidden, false);
  assert.equal(elements.get('.effort-label').textContent, 'automatic');
  assert.equal(elements.get('.effort-picker').title, 'Reasoning effort: automatic');
  assert.equal(elements.get('.effort-label').attributes.get('aria-hidden'), 'false');
  assert.equal(elements.get('.effort-chevron').hidden, true);
  assert.equal(elements.get('.effort-select').hidden, true);
  assert.equal(elements.get('.effort-select').disabled, true);
  composer.setModels(catalog());
  assert.equal(elements.get('.effort-select').hidden, false);
  assert.equal(elements.get('.effort-select').disabled, false);
  assert.equal(elements.get('.effort-chevron').hidden, false);
  assert.equal(elements.get('.effort-label').attributes.get('aria-hidden'), 'true');
});

test('session hydration can arrive before catalog metadata and preserves call options', () => {
  const { composer } = createComposer();
  composer.setModelSelection(selection('second', 'shared', 'medium', 4096));
  assert.equal(composer.getModelSelection(), null);
  composer.setModels(catalog());
  assert.deepEqual(composer.getModelSelection(), selection('second', 'shared', 'medium', 4096));
  composer.setModels(catalog());
  assert.deepEqual(composer.getModelSelection(), selection('second', 'shared', 'medium', 4096));
});

test('explicit model picks use the highest configured effort and distinguish providers', () => {
  const { composer, elements } = createComposer();
  composer.setModels(catalog());
  elements.get('.model-select').change('1');
  assert.deepEqual(composer.getModelSelection(), selection('second', 'shared', 'max'));
  assert.equal(elements.get('.model-label').textContent, 'Second provider/shared');
  assert.equal(elements.get('.effort-label').textContent, 'max');
  elements.get('.model-select').change('0');
  assert.deepEqual(composer.getModelSelection(), selection('first', 'shared', 'high'));
});

test('changing effort preserves other call options and normalizes unsupported levels', () => {
  const { composer, elements } = createComposer();
  composer.setModels(catalog());
  composer.setModelSelection(selection('second', 'shared', 'medium', 2048));
  elements.get('.effort-select').change('off');
  assert.deepEqual(composer.getModelSelection(), selection('second', 'shared', 'off', 2048));
  composer.setModelSelection(selection('first', 'shared', 'off', -1));
  assert.deepEqual(composer.getModelSelection(), selection('first', 'shared', 'low'));
  assert.deepEqual(elements.get('.effort-select').children.map(option => option.value), ['low', 'high']);
});

test('models without reasoning hide the thinking selector and clear stale effort', () => {
  const { composer, elements } = createComposer();
  composer.setModels(catalog());
  elements.get('.model-select').change('2');
  assert.deepEqual(composer.getModelSelection(), selection('first', 'plain', null));
  assert.equal(elements.get('.effort-picker').hidden, true);
  assert.equal(elements.get('.effort-select').disabled, true);
  assert.equal(elements.get('.effort-select').children.length, 0);
});

test('removed models fall back to the current configured default', () => {
  const { composer } = createComposer();
  composer.setModels(catalog());
  composer.setModelSelection(selection('second', 'shared', 'medium'));
  const updated = catalog();
  updated.models.splice(1, 1);
  composer.setModels(updated);
  assert.deepEqual(composer.getModelSelection(), updated.defaultSelection);
  composer.setModels({ models: updated.models, defaultSelection: null });
  composer.setModelSelection(selection('missing', 'missing', 'max'));
  assert.deepEqual(composer.getModelSelection(), selection('first', 'shared', 'low'));
});

test('empty catalog and failed requests disable choices without blocking ordinary messages', () => {
  const sends = [];
  const { composer, elements } = createComposer({ onSend: (...args) => sends.push(args) });
  for (const metadata of [{ models: [], defaultSelection: null }, null]) {
    composer.setModels(metadata);
    assert.equal(elements.get('.model-select').disabled, true);
    assert.equal(elements.get('.effort-picker').hidden, true);
    assert.equal(composer.getModelSelection(), null);
  }
  assert.equal(elements.get('.model-select').textContent, 'Models unavailable');
  assert.equal(elements.get('.model-label').textContent, 'Models unavailable');
  composer.setText('still send using the desktop default');
  composer.emitSend();
  assert.equal(sends[0][2], null);
  composer.setModels(catalog());
  assert.equal(elements.get('.model-select').disabled, false);
});

test('sending carries a copied selection and clearing input does not reset the model', () => {
  const sends = [];
  const { composer, elements } = createComposer({ onSend: (...args) => sends.push(args) });
  composer.setModels(catalog());
  composer.setText('  run tests  ');
  elements.get('.effort-select').change('low');
  composer.emitSend();
  assert.deepEqual(sends[0], ['run tests', [], selection('first', 'shared', 'low')]);
  sends[0][2].options.reasoningLevel = 'changed';
  composer.clear();
  composer.setMode('yolo');
  assert.deepEqual(composer.getModelSelection(), selection('first', 'shared', 'low'));
});

test('only explicit model and effort changes replace a withdrawn message model intent', () => {
  const changes = [];
  const { composer, elements } = createComposer({ onModelSelectionChange: selection => changes.push(selection) });
  composer.setModels(catalog());
  composer.setModelSelection(selection('second', 'shared', 'medium', 4096));
  composer.setModels(catalog());
  assert.deepEqual(changes, []);
  elements.get('.effort-select').change('max');
  assert.deepEqual(changes, [selection('second', 'shared', 'max', 4096)]);
  elements.get('.model-select').change('0');
  assert.deepEqual(changes[1], selection('first', 'shared', 'high'));
});

test('the image attachment button opens the file picker and respects the disabled state', () => {
  const { composer, elements } = createComposer();
  const button = elements.get('.composer-attach');
  const input = elements.get('.composer-file');
  assert.match(button.innerHTML, /<rect x="3" y="3" width="18" height="18"/);
  assert.match(button.innerHTML, /m21 15-5-5L5 21/);
  button.click();
  assert.equal(input.clicks, 1);
  composer.setDisabled(true);
  button.click();
  assert.equal(input.clicks, 1);
  composer.dispose();
  assert.equal(button.listeners.size, 0);
  assert.equal(input.listeners.size, 0);
});

test('file selection processes every chosen local image and resets the picker for reuse', async () => {
  const { composer, elements } = createComposer();
  const input = elements.get('.composer-file');
  const files = [{ name: 'first.png', type: 'image/png' }, { name: 'second.jpg', type: 'image/jpeg' }];
  const added = [];
  composer.addFile = async file => added.push(file);
  input.files = files;
  input.value = 'local images';
  await input.listeners.get('change')();
  assert.deepEqual(added, files);
  assert.equal(input.value, '');
  composer.dispose();
});

test('model capabilities gate audio and video without dropping files on model changes', async () => {
  const sends = [];
  const { composer, elements } = createComposer({ onSend: (...args) => sends.push(args) });
  const data = catalog();
  data.models[0].supportsAudio = true;
  data.models[1].supportsVideo = true;
  composer.setModels(data);
  const input = elements.get('.composer-file');
  assert.match(input.accept, /\.wav/);
  assert.doesNotMatch(input.accept, /\.mov/);
  const sound = new File(['talk'], 'talk.webm', { type: 'audio/webm; codecs=opus' });
  await composer.addFile(sound);
  assert.equal(composer.canSend(), true);
  composer.emitSend();
  assert.equal(sends[0][0], '');
  assert.equal(sends[0][1][0].mimeType, 'audio/webm');
  assert.equal(sends[0][1][0].blob, sound);
  assert.equal(sends[0][1][0].base64Data, undefined);
  elements.get('.model-select').change('1');
  assert.match(input.accept, /\.mov/);
  assert.doesNotMatch(input.accept, /\.wav/);
  assert.equal(composer.canSend(), false);
  assert.equal(elements.get('.composer-send').disabled, true);
  assert.match(elements.get('.attach-error').textContent, /supports audio/);
  assert.equal(composer.getImages()[0].blob, sound);
  elements.get('.model-select').change('0');
  assert.equal(composer.canSend(), true);
  elements.get('.model-select').change('2');
  assert.equal(input.accept, 'image/*');
  composer.clear();
  elements.get('.model-select').change('0');
  await composer.addFile(new File(['audio'], 'audio-only.webm', { type: 'video/webm' }));
  assert.equal(composer.canSend(), true);
  composer.dispose();
});

test('media previews use local object URLs and release players and URLs on remove, clear, transfer and dispose', async t => {
  let serial = 0;
  const revoked = [];
  t.mock.method(URL, 'createObjectURL', () => `blob:preview-${++serial}`);
  t.mock.method(URL, 'revokeObjectURL', url => revoked.push(url));
  const { composer, elements } = createComposer();
  const data = catalog();
  Object.assign(data.models[0], { supportsVideo: true, supportsAudio: true });
  composer.setModels(data);
  await composer.addFile(new File(['film'], 'clip.mp4', { type: '' }));
  const row = elements.get('.attach-row');
  const [label, video, remove] = row.children[0].children;
  assert.equal(label.textContent, 'clip.mp4');
  assert.equal(video.tagName, 'video');
  assert.equal(video.controls, true);
  assert.equal(video.playsInline, true);
  assert.equal(video.src, 'blob:preview-1');
  composer.setDisabled(true);
  remove.click();
  assert.equal(composer.getImages().length, 1);
  composer.setDisabled(false);
  remove.click();
  assert.equal(video.paused, true);
  assert.equal(video.src, undefined);
  assert.equal(row.hidden, true);
  await composer.addFile(new File(['sound'], 'talk.wav', { type: 'audio/x-wav' }));
  assert.equal(row.children[0].children[1].tagName, 'audio');
  const taken = composer.takeImages();
  assert.equal(taken[0].mimeType, 'audio/wav');
  assert.deepEqual(revoked, ['blob:preview-1']);
  composer.setImages(taken);
  composer.clear();
  composer.setImages([{ ...taken[0], previewUrl: null }]);
  const restored = row.children[0].children[1];
  assert.equal(restored.src, 'blob:preview-3');
  composer.dispose();
  assert.equal(restored.paused, true);
  assert.deepEqual(revoked, ['blob:preview-1', 'blob:preview-2', 'blob:preview-3']);
});

test('unsupported, empty, mismatched and oversized media are rejected before creating a preview', async t => {
  const { composer, elements } = createComposer();
  const data = catalog();
  Object.assign(data.models[0], { supportsVideo: true, supportsAudio: true });
  composer.setModels(data);
  const mib = 1024 * 1024;
  const urls = t.mock.method(URL, 'createObjectURL', () => 'blob:test');
  for (const [name, type, size] of [['x.flac', 'audio/flac', 1], ['x.mp3', 'video/mp4', 1], ['x.wav', 'audio/wav', 0],
    ['big.wav', 'audio/wav', 100 * mib + 1], ['big.mkv', '', 512 * mib + 1], ['../unsafe.mp4', 'video/mp4', 1]]) {
    await composer.addFile({ name, type, size });
    assert.equal(composer.hasContent(), false);
    assert.equal(elements.get('.attach-error').hidden, false);
  }
  assert.equal(urls.mock.callCount(), 0);
  await composer.addFile({ name: 'audio.m4a', type: 'audio/mp4', size: 100 * mib });
  await composer.addFile({ name: 'clip.m4v', type: 'video/x-m4v', size: 412 * mib });
  assert.equal(composer.getImages().length, 2);
  await composer.addFile({ name: 'clip.avi', type: 'video/avi', size: 1 });
  assert.equal(composer.getImages().length, 2);
  assert.match(elements.get('.attach-error').textContent, /512 MiB in total/);
  composer.clear();
  for (let i = 0; i < 9; i++) await composer.addFile({ name: 'x.ogg', type: 'application/ogg', size: 1 });
  assert.equal(composer.getImages().length, 8);
  assert.match(elements.get('.attach-error').textContent, /8 files/);
  composer.dispose();
});

test('attachment preparation blocks sending and notifies queue controls about draft changes', () => {
  let changes = 0;
  const { composer, elements } = createComposer({ onChange: () => changes++ });
  const before = changes;
  composer.setText('draft');
  assert.ok(changes > before);
  assert.equal(composer.canSend(), true);
  composer.pendingFiles = 1;
  composer.update();
  assert.equal(composer.canSend(), false);
  assert.equal(elements.get('.composer-send').disabled, true);
  composer.pendingFiles = 0;
  composer.update();
  assert.equal(composer.canSend(), true);
  assert.equal(elements.get('.composer-send').disabled, false);
});

test('readiness and sending disable both selectors and disposal removes their listeners', () => {
  const { composer, elements } = createComposer();
  composer.setModels(catalog());
  for (const blocked of [true, false]) {
    composer.setDisabled(blocked);
    assert.equal(elements.get('.model-select').disabled, blocked);
    assert.equal(elements.get('.effort-select').disabled, blocked);
  }
  composer.setReady(false);
  assert.equal(elements.get('.model-select').disabled, true);
  assert.equal(elements.get('.effort-select').disabled, true);
  composer.setReady(true);
  assert.equal(elements.get('.model-select').disabled, false);
  composer.dispose();
  assert.equal(elements.get('.model-select').listeners.size, 0);
  assert.equal(elements.get('.effort-select').listeners.size, 0);
});

test('slash parsing works without popup DOM and ordinary drafts never require discovery', async () => {
  const { composer } = createComposer();
  let loads = 0;
  composer.setSlashSource('workspace:one', async () => {
    loads++;
    return { entries: [
      { name: 'ServerPlan', description: 'Server metadata', kind: 'plan' },
      { name: 'Review', description: 'Skill metadata only', kind: 'skill' },
    ] };
  });
  composer.setText('ordinary draft');
  assert.equal(await composer.parseCommand('ordinary draft'), null);
  assert.equal(loads, 0);
  assert.deepEqual(await composer.parseCommand(' /serverplan  inspect '),
    { name: 'ServerPlan', kind: 'plan', prompt: 'inspect' });
  assert.equal(await composer.parseCommand('/Review inspect'), null);
  assert.equal(await composer.parseCommand('/plan inspect'), null);
  assert.equal(loads, 1);
  composer.clear();
  composer.setDisabled(true);
  composer.setReady(false);
  composer.dispose();
});

test('failed slash discovery rejects without clearing a draft in the minimal composer DOM', async () => {
  const { composer } = createComposer();
  composer.setSlashSource('workspace:offline', async () => { throw new Error('Offline metadata'); });
  composer.setText('/ServerPlan inspect');
  await assert.rejects(composer.parseCommand(composer.getText()), /Offline metadata/);
  assert.equal(composer.getText(), '/ServerPlan inspect');
  composer.dispose();
});

test('typing measures the textarea once and preserves the send icon and change notifications', () => {
  let changes = 0;
  const { composer, elements } = createComposer({ onChange: () => changes++ });
  const input = elements.get('.composer-input');
  const send = elements.get('.composer-send');
  let reads = 0, writes = 0, iconWrites = 0, html = send.innerHTML;
  Object.defineProperty(input, 'scrollHeight', { get() { reads++; return 72; } });
  Object.defineProperty(input.style, 'height', { set() { writes++; } });
  Object.defineProperty(send, 'innerHTML', { get: () => html, set(value) { iconWrites++; html = value; } });
  const before = changes;
  for (const text of ['h', 'he', 'hello']) {
    input.value = text;
    input.listeners.get('input')();
  }
  assert.equal(reads, 3);
  assert.equal(writes, 6);
  assert.equal(iconWrites, 0);
  assert.equal(changes, before + 3);
  for (let index = 0; index < 20; index++) composer.update();
  composer.setReady(false);
  composer.setDisabled(true);
  assert.equal(reads, 3);
  assert.equal(iconWrites, 0);
  composer.dispose();
});

test('send and stop icons change only when the action changes', () => {
  let busy = false;
  const { composer, elements } = createComposer({ getBusy: () => busy });
  const send = elements.get('.composer-send');
  let iconWrites = 0, html = send.innerHTML;
  Object.defineProperty(send, 'innerHTML', { get: () => html, set(value) { iconWrites++; html = value; } });
  busy = true;
  composer.update();
  assert.equal(send.attributes.get('aria-label'), 'Stop');
  assert.equal(send.title, 'Stop');
  assert.equal(iconWrites, 1);
  composer.update();
  assert.equal(iconWrites, 1);
  composer.setText('draft');
  assert.equal(send.attributes.get('aria-label'), 'Send');
  assert.equal(iconWrites, 2);
  composer.setText('more text');
  assert.equal(iconWrites, 2);
  composer.clear();
  assert.equal(send.attributes.get('aria-label'), 'Stop');
  assert.equal(iconWrites, 3);
  busy = false;
  composer.update();
  assert.equal(send.attributes.get('aria-label'), 'Send');
  assert.equal(send.disabled, true);
  assert.equal(iconWrites, 4);
  composer.dispose();
});

test('restored and cleared text resize once and remain capped', () => {
  const { composer, elements } = createComposer();
  const input = elements.get('.composer-input');
  let reads = 0, height = 300;
  Object.defineProperty(input, 'scrollHeight', { get() { reads++; return height; } });
  composer.setText('long restored draft');
  assert.equal(reads, 1);
  assert.equal(input.style.height, '160px');
  height = 40;
  composer.clear();
  assert.equal(reads, 2);
  assert.equal(input.style.height, '40px');
  composer.dispose();
});

test('textarea width and visibility changes resize without reacting to height-only notifications', () => {
  const previous = globalThis.ResizeObserver;
  let observer;
  globalThis.ResizeObserver = class {
    constructor(callback) { this.callback = callback; observer = this; }
    observe(target) { this.target = target; }
    disconnect() { this.disconnected = true; }
  };
  let composer;
  try {
    const view = createComposer();
    composer = view.composer;
    const input = view.elements.get('.composer-input');
    assert.equal(observer.target, input);
    let reads = 0;
    Object.defineProperty(input, 'scrollHeight', { get() { reads++; return 80; } });
    const resize = width => observer.callback([{ target: input, contentRect: { width } }]);
    resize(400);
    resize(400);
    assert.equal(reads, 1);
    resize(200);
    assert.equal(reads, 2);
    resize(0);
    resize(200);
    assert.equal(reads, 3);
    composer.dispose();
    assert.equal(observer.disconnected, true);
    resize(100);
    assert.equal(reads, 3);
  } finally {
    composer?.dispose();
    if (previous === undefined) delete globalThis.ResizeObserver;
    else globalThis.ResizeObserver = previous;
  }
});

test('hidden drafts get one reveal remeasure without continuously polling hidden composers', () => {
  const previous = { requestAnimationFrame: globalThis.requestAnimationFrame, cancelAnimationFrame: globalThis.cancelAnimationFrame };
  const frames = new Map();
  let nextFrame = 0, composer;
  globalThis.requestAnimationFrame = callback => { frames.set(++nextFrame, callback); return nextFrame; };
  globalThis.cancelAnimationFrame = id => frames.delete(id);
  const flush = () => {
    const pending = [...frames.values()];
    frames.clear();
    for (const callback of pending) callback();
  };
  try {
    const view = createComposer();
    composer = view.composer;
    const input = view.elements.get('.composer-input');
    let height = 0;
    Object.defineProperty(input, 'scrollHeight', { get: () => height });
    composer.setText('restored while hidden');
    composer.setText('changed before reveal');
    assert.equal(frames.size, 1);
    height = 120;
    flush();
    assert.equal(input.style.height, '120px');
    assert.equal(frames.size, 0);
    height = 0;
    composer.clear();
    flush();
    assert.equal(frames.size, 0);
    composer.setText('still hidden');
    assert.equal(frames.size, 1);
    composer.dispose();
    assert.equal(frames.size, 0);
  } finally {
    composer?.dispose();
    for (const [name, value] of Object.entries(previous)) {
      if (value === undefined) delete globalThis[name];
      else globalThis[name] = value;
    }
  }
});

test('workflow badges are optional and do not change the plan badge or submission contract', () => {
  const badges = new Map(['.plan-badge', '.workflow-badge', '.composer-status'].map(selector => [selector, new Element()]));
  const composer = new Composer({ querySelector: selector => badges.get(selector) || null });
  composer.setPlan(true);
  composer.setWorkflows(['plan', 'orchestrator']);
  assert.equal(badges.get('.plan-badge').hidden, false);
  assert.equal(badges.get('.workflow-badge').hidden, false);
  assert.equal(badges.get('.composer-status').hidden, false);
  composer.setWorkflows(['unsupported']);
  assert.equal(badges.get('.workflow-badge').hidden, true);
  assert.equal(badges.get('.composer-status').hidden, true);
  assert.equal(badges.get('.plan-badge').hidden, false);
  composer.dispose();
});
