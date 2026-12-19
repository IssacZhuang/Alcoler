import { icon } from './util.js';
import { SlashAutocomplete } from './slash.js';

const MAX_IMAGE_EDGE = 1568;
const JPEG_QUALITY = 0.85;
const MAX_TEXTAREA_HEIGHT = 160;
const MODES = ['build', 'edit', 'yolo'];
const MIB = 1024 * 1024;
const MAX_ATTACHMENTS = 8;
const MEDIA_TYPES = {
  wav: ['audio/wav', 'audio/wave', 'audio/x-wav', 'audio/vnd.wave'],
  mp3: ['audio/mpeg', 'audio/mp3', 'audio/x-mp3', 'audio/mpeg3', 'audio/x-mpeg'],
  m4a: ['audio/mp4', 'audio/m4a', 'audio/x-m4a'],
  ogg: ['audio/ogg', 'audio/x-ogg', 'application/ogg'],
  webm: ['video/webm', 'audio/webm'],
  mp4: ['video/mp4', 'video/m4v', 'video/x-m4v'],
  mov: ['video/quicktime', 'video/mov', 'video/x-quicktime'],
  mkv: ['video/x-matroska', 'video/matroska', 'video/mkv', 'video/x-mkv'],
  avi: ['video/x-msvideo', 'video/avi', 'video/x-avi', 'video/msvideo'],
  m4v: ['video/mp4', 'video/m4v', 'video/x-m4v'],
};

function mediaAttachment(fileName, type, blob) {
  const mime = String(type || '').split(';', 1)[0].trim().toLowerCase();
  if (!fileName) {
    const extension = Object.keys(MEDIA_TYPES).find(key => MEDIA_TYPES[key].includes(mime));
    if (extension) fileName = `attachment.${extension}`;
  }
  const dot = fileName?.lastIndexOf('.') ?? -1;
  const extension = dot > 0 ? fileName.slice(dot + 1).toLowerCase() : '';
  const formats = Object.hasOwn(MEDIA_TYPES, extension) && MEDIA_TYPES[extension];
  if (!formats || (mime && mime !== 'application/octet-stream' && !formats.includes(mime)))
    throw new Error('Choose a supported audio or video file with a matching extension.');
  if (fileName.length > 255 || /[\x00-\x1f\x7f-\x9f/\\:<>"|?*]/.test(fileName) || !/[^. ]/.test(fileName.slice(0, dot))
      || /^(?:con|prn|aux|nul|com\d|lpt\d)\s*\./i.test(fileName))
    throw new Error('Rename the attachment to a valid file name.');
  const mimeType = mime === 'audio/webm' ? mime : formats[0];
  if (!blob.size) throw new Error('Cannot attach an empty file.');
  const limit = mimeType.startsWith('audio/') ? 100 : 512;
  if (blob.size > limit * MIB) throw new Error(`This file exceeds the ${limit} MiB ${mimeType.split('/')[0]} limit.`);
  return { mimeType, fileName, blob };
}

export async function restoreAttachment(part, blob) {
  const mimeType = part.mimeType || blob.type || 'image/jpeg';
  if (!mimeType.toLowerCase().startsWith('image/')) return mediaAttachment(part.fileName, mimeType, blob);
  return { mimeType, base64Data: await blobToBase64(blob) };
}

function attachmentBytes(item) {
  if (item.blob) return item.blob.size;
  const data = item.base64Data || '';
  return data.length / 4 * 3 - (data.endsWith('==') ? 2 : data.endsWith('=') ? 1 : 0);
}

function supports(model, kind) {
  return kind === 'audio' ? model?.supportsAudio === true : model?.supportsVideo === true;
}

export class Composer {
  constructor(root, options = {}) {
    if (!root) throw new Error('Composer root is required');
    this.root = root;
    this.opts = options;
    this.input = root.querySelector('.composer-input');
    this.sendBtn = root.querySelector('.composer-send');
    this.attachBtn = root.querySelector('.composer-attach');
    this.fileInput = root.querySelector('.composer-file');
    this.attachRow = root.querySelector('.attach-row');
    this.attachError = root.querySelector('.attach-error');
    this.uploadStatus = root.querySelector('.attach-upload');
    this.fileError = '';
    this.fileGeneration = 0;
    this.modeSelect = root.querySelector('.mode-select');
    this.modeIcon = root.querySelector('.mode-icon');
    this.planBadge = root.querySelector('.plan-badge');
    this.workflowBadge = root.querySelector('.workflow-badge');
    this.statusRow = root.querySelector('.composer-status');
    this.modelSelect = root.querySelector('.model-select');
    this.modelPicker = root.querySelector('.model-picker');
    this.modelLabel = root.querySelector('.model-label');
    this.modelChevron = root.querySelector('.model-chevron');
    this.effortSelect = root.querySelector('.effort-select');
    this.effortPicker = root.querySelector('.effort-picker');
    this.effortLabel = root.querySelector('.effort-label');
    this.effortIcon = root.querySelector('.effort-icon');
    this.effortChevron = root.querySelector('.effort-chevron');
    this.models = [];
    this.defaultSelection = null;
    this.modelSelection = null;
    this.images = [];
    this.pendingFiles = 0;
    this.ready = false;
    this.disabled = false;
    this.disposed = false;
    this.slash = new SlashAutocomplete(this.input, root.querySelector('.slash-popup'), {
      root, onComplete: () => { this.autosize(); this.update(); },
    });

    if (this.attachBtn) this.attachBtn.innerHTML = icon('image');
    if (this.modeIcon) this.modeIcon.innerHTML = icon('wrench');
    if (this.modelChevron) this.modelChevron.innerHTML = icon('chevron-down');
    if (this.effortIcon) this.effortIcon.innerHTML = icon('brain');
    if (this.effortChevron) this.effortChevron.innerHTML = icon('chevron-down');

    this._onInput = () => { this.autosize(); this.update(); this.slash.refresh(); };
    this._onKeyDown = e => {
      if (e.isComposing || this.slash.composing || e.keyCode === 229) return;
      if (this.slash.handleKeyDown(e)) return;
      if (e.key !== 'Enter' || e.shiftKey) return;
      if (!desktopKeyboard()) return;
      e.preventDefault();
      if (!this.canSend()) return;
      this.emitSend();
    };
    this._onSendClick = () => {
      if (this.disabled) return;
      const busy = this.isBusy();
      if (busy && !this.hasContent()) {
        if (this.opts.canStop && !this.opts.canStop()) return;
        if (this.opts.onStop) this.opts.onStop();
        return;
      }
      if (!this.canSend()) return;
      this.emitSend();
    };
    this._onAttachClick = () => {
      if (this.disabled || !this.fileInput) return;
      this.fileInput.click();
    };
    this._onFilesChange = async () => {
      if (!this.fileInput) return;
      const files = [...this.fileInput.files];
      this.fileInput.value = '';
      const generation = this.fileGeneration;
      this.fileError = '';
      for (const file of files) {
        if (generation !== this.fileGeneration || this.disposed) break;
        await this.addFile(file);
      }
    };
    this._onModeChange = () => {
      if (!this.modeSelect) return;
      const value = MODES.includes(this.modeSelect.value) ? this.modeSelect.value : 'build';
      this.applyModeStyle();
      if (this.opts.onModeChange) this.opts.onModeChange(value);
    };

    this._onModelChange = () => {
      const model = this.models[Number(this.modelSelect?.value)];
      if (!model || this.disabled) return;
      this.setModelSelection({
        providerId: model.providerId,
        modelId: model.modelId,
        options: { reasoningLevel: model.reasoningLevels.at(-1) ?? null },
      });
      if (this.opts.onModelSelectionChange) this.opts.onModelSelectionChange(this.getModelSelection());
    };
    this._onEffortChange = () => {
      const selection = this.getModelSelection();
      if (!selection || this.disabled) return;
      this.setModelSelection({ ...selection, options: { ...selection.options, reasoningLevel: this.effortSelect.value } });
      if (this.opts.onModelSelectionChange) this.opts.onModelSelectionChange(this.getModelSelection());
    };

    if (this.input) {
      this.input.addEventListener('input', this._onInput);
      this.input.addEventListener('keydown', this._onKeyDown);
    }
    if (this.sendBtn) this.sendBtn.addEventListener('click', this._onSendClick);
    if (this.attachBtn) this.attachBtn.addEventListener('click', this._onAttachClick);
    if (this.fileInput) this.fileInput.addEventListener('change', this._onFilesChange);
    if (this.modeSelect) this.modeSelect.addEventListener('change', this._onModeChange);
    if (this.modelSelect) this.modelSelect.addEventListener('change', this._onModelChange);
    if (this.effortSelect) this.effortSelect.addEventListener('change', this._onEffortChange);

    this._onResize = () => {
      this.autosize();
      if (this.slash.active) this.slash.fitPopup();
    };
    if (this.input && typeof ResizeObserver === 'function') {
      this.resizeObserver = new ResizeObserver(entries => {
        if (this.disposed) return;
        const width = entries[0]?.contentRect.width;
        if (width === this.inputWidth) return;
        this.inputWidth = width;
        if (width > 0) this._onResize();
      });
      this.resizeObserver.observe(this.input);
    } else {
      globalThis.addEventListener?.('resize', this._onResize);
    }
    this.renderAttachRow();
    this.autosize();
    this.update();
  }

  setSlashSource(key, loadCatalog) {
    this.slash.setSource(key, loadCatalog);
  }

  async parseCommand(text) {
    return this.slash.parseCommand(text);
  }

  setReady(ready) {
    this.ready = !!ready;
    this.slash.setEnabled(this.ready && !this.disabled);
    this.update();
  }

  setDisabled(disabled) {
    this.disabled = !!disabled;
    this.slash.setEnabled(this.ready && !this.disabled);
    if (this.input) this.input.disabled = this.disabled;
    if (this.attachBtn) this.attachBtn.disabled = this.disabled;
    for (const remove of this.attachRow?.querySelectorAll?.('.attach-remove') || []) remove.disabled = this.disabled;
    if (!this.disabled && this.uploadStatus) this.uploadStatus.hidden = true;
    if (this.modeSelect) this.modeSelect.disabled = this.disabled;
    if (this.sendBtn) this.sendBtn.disabled = this.disabled || !this.ready;
    this.update();
  }

  setText(text) {
    this.slash.reset();
    if (!this.input) return;
    this.input.value = String(text ?? '');
    this.autosize();
    this.update();
  }

  setImages(images) {
    this.revokeImages();
    this.images = [];
    for (const image of Array.isArray(images) ? images : []) {
      if (!image) continue;
      if (image.blob) {
        this.images.push({ ...image, previewUrl: image.previewUrl || URL.createObjectURL(image.blob) });
        continue;
      }
      const mimeType = image.mimeType || 'image/jpeg';
      const base64Data = String(image.base64Data || '');
      let previewUrl = image.previewUrl || '';
      if (!previewUrl && base64Data) {
        try {
          previewUrl = URL.createObjectURL(base64ToBlob(base64Data, mimeType));
        } catch {
          previewUrl = '';
        }
      }
      if (!base64Data && !previewUrl) continue;
      this.images.push({ mimeType, base64Data, previewUrl });
    }
    this.renderAttachRow();
    this.update();
  }

  // Transfers preview URL ownership to the caller; the composer stops tracking them.
  takeImages() {
    const images = this.images.slice();
    this.images = [];
    this.renderAttachRow();
    this.update();
    return images;
  }

  setMode(mode) {
    if (!this.modeSelect) return;
    const value = String(mode || '').toLowerCase();
    this.modeSelect.value = MODES.includes(value) ? value : 'build';
    this.applyModeStyle();
  }

  applyModeStyle() {
    if (!this.modeSelect) return;
    const picker = this.modeSelect.closest('.mode-picker');
    if (picker) picker.classList.toggle('full-access', this.modeSelect.value === 'yolo');
    this.modeSelect.title = this.modeSelect.selectedOptions?.[0]?.textContent || this.modeSelect.value;
  }

  setModels(catalog) {
    this.models = (Array.isArray(catalog?.models) ? catalog.models : [])
      .filter(model => typeof model?.providerId === 'string' && typeof model.modelId === 'string')
      .map(model => ({ ...model, reasoningLevels: Array.isArray(model.reasoningLevels)
        ? [...new Set(model.reasoningLevels.filter(level => typeof level === 'string' && level))] : [] }));
    this.defaultSelection = catalog?.defaultSelection || null;
    if (this.modelSelect) {
      this.modelSelect.textContent = '';
      if (!this.models.length) {
        const label = catalog ? 'No models configured' : 'Models unavailable';
        this.addOption(this.modelSelect, '', label);
        if (this.modelLabel) this.modelLabel.textContent = label;
        this.modelSelect.title = catalog ? 'Configure models in the desktop app' : 'Refresh sessions to retry';
      }
      this.models.forEach((model, index) => {
        this.addOption(this.modelSelect, String(index), `${model.providerLabel || model.providerId}/${model.modelId}`);
      });
    }
    this.setModelSelection(this.modelSelection);
  }

  addOption(select, value, text) {
    const option = document.createElement('option');
    option.value = value;
    option.textContent = text;
    select.appendChild(option);
  }

  setModelSelection(selection) {
    this.modelSelection = selection ? { ...selection, options: { ...selection.options } } : null;
    const matches = candidate => this.models.findIndex(model =>
      model.providerId === candidate?.providerId && model.modelId === candidate?.modelId);
    let index = matches(this.modelSelection);
    if (index < 0) {
      index = matches(this.defaultSelection);
      this.modelSelection = index >= 0 ? this.defaultSelection : null;
    }
    if (index < 0 && this.models.length) index = 0;
    const model = this.models[index];
    if (model) {
      const options = this.modelSelection?.options || {};
      this.modelSelection = {
        providerId: model.providerId,
        modelId: model.modelId,
        options: {
          reasoningLevel: model.reasoningLevels.includes(options.reasoningLevel)
            ? options.reasoningLevel : model.reasoningLevels[0] ?? null,
          maxOutputTokens: Number.isInteger(options.maxOutputTokens) && options.maxOutputTokens > 0
            ? options.maxOutputTokens : null,
        },
      };
      const label = `${model.providerLabel || model.providerId}/${model.modelId}`;
      if (this.modelLabel) this.modelLabel.textContent = label;
      if (this.modelSelect) {
        this.modelSelect.value = String(index);
        this.modelSelect.title = label;
      }
    } else if (selection) {
      this.modelSelection = { ...selection, options: { ...selection.options } };
    }
    if (this.effortSelect) {
      this.effortSelect.textContent = '';
      for (const level of model?.reasoningLevels || []) this.addOption(this.effortSelect, level, level);
      this.effortSelect.value = this.modelSelection?.options?.reasoningLevel ?? '';
      this.effortSelect.hidden = (model?.reasoningLevels.length || 0) < 2;
    }
    if (this.effortLabel) {
      this.effortLabel.textContent = this.modelSelection?.options?.reasoningLevel ?? '';
      this.effortLabel.setAttribute('aria-hidden', String((model?.reasoningLevels.length || 0) > 1));
    }
    if (this.effortChevron) this.effortChevron.hidden = (model?.reasoningLevels.length || 0) < 2;
    if (this.effortPicker) {
      this.effortPicker.hidden = !model?.reasoningLevels.length;
      this.effortPicker.title = this.modelSelection?.options?.reasoningLevel
        ? `Reasoning effort: ${this.modelSelection.options.reasoningLevel}` : 'Reasoning effort';
      this.effortPicker.classList.toggle('is-static', (model?.reasoningLevels.length || 0) < 2);
    }
    this.updateFilePicker(model);
    this.update();
  }

  updateFilePicker(model) {
    this.selectedModel = model;
    this.fileError = '';
    const kinds = ['audio', 'video'].filter(kind => supports(model, kind));
    const accept = new Set(['image/*']);
    for (const [ext, types] of Object.entries(MEDIA_TYPES)) {
      for (const type of ext === 'webm' ? types : [types[0]]) {
        if (!kinds.includes(type.split('/')[0])) continue;
        accept.add(`.${ext}`);
        accept.add(type);
      }
    }
    if (this.fileInput) this.fileInput.accept = [...accept].join(',');
    if (this.attachBtn) {
      const label = `Attach ${['images', ...kinds].join(', ')}`;
      this.attachBtn.title = label;
      this.attachBtn.setAttribute('aria-label', label);
      this.attachBtn.innerHTML = icon(kinds.length ? 'paperclip' : 'image');
    }
  }

  attachmentProblem(items = this.images) {
    if (items.length > MAX_ATTACHMENTS) return `Attach up to ${MAX_ATTACHMENTS} files per message.`;
    let total = 0;
    for (const item of items) {
      total += attachmentBytes(item);
      if (item.blob) {
        const kind = item.mimeType.split('/')[0];
        // Browsers also label audio-only WebM files as video; the kernel probes the actual tracks.
        if (item.mimeType === 'video/webm' && supports(this.selectedModel, 'audio')) continue;
        if (!supports(this.selectedModel, kind)) return `Choose a model that supports ${kind} or remove the ${kind} attachment.`;
      }
    }
    return total > 512 * MIB ? 'Attachments cannot exceed 512 MiB in total.' : '';
  }

  getModelSelection() {
    if (!this.models.length || !this.modelSelection) return null;
    return { ...this.modelSelection, options: { ...this.modelSelection.options } };
  }

  setPlan(enabled) {
    if (this.planBadge) this.planBadge.hidden = !enabled;
  }

  setWorkflows(active) {
    const enabled = Array.isArray(active) && active.some(name => String(name).toLowerCase() === 'orchestrator');
    if (this.workflowBadge) this.workflowBadge.hidden = !enabled;
    if (this.statusRow) this.statusRow.hidden = !enabled;
  }

  getText() {
    return this.input ? this.input.value : '';
  }

  getImages() {
    return this.images.map(image => ({ ...image }));
  }

  showTransfer(message = 'Uploading attachments...') {
    if (!this.uploadStatus) return;
    this.uploadStatus.textContent = message;
    this.uploadStatus.hidden = false;
  }

  clear() {
    this.slash.reset();
    if (this.input) this.input.value = '';
    this.autosize();
    this.revokeImages();
    this.images = [];
    this.renderAttachRow();
    this.update();
  }

  focus() {
    if (this.input) this.input.focus();
  }

  update() {
    if (this.disposed) return;
    const selectionDisabled = this.disabled || !this.ready || !this.models.length;
    if (this.modelSelect) this.modelSelect.disabled = selectionDisabled;
    if (this.modelPicker) this.modelPicker.classList.toggle('is-disabled', selectionDisabled);
    if (this.effortSelect) this.effortSelect.disabled = selectionDisabled || this.effortSelect.hidden;
    if (this.effortPicker) this.effortPicker.classList.toggle('is-disabled', selectionDisabled);
    const problem = this.attachmentProblem();
    if (this.attachError) {
      const error = problem || this.fileError;
      if (this.attachError.textContent !== error) this.attachError.textContent = error;
      this.attachError.hidden = !error;
    }
    if (!this.sendBtn) return;
    const busy = this.isBusy();
    const hasContent = this.hasContent();
    const wantsStop = busy && !hasContent;
    const canStop = !this.opts.canStop || !!this.opts.canStop();
    const showStop = wantsStop && canStop;
    if (this.showStop !== showStop) {
      this.showStop = showStop;
      this.sendBtn.classList.toggle('stop', showStop);
      this.sendBtn.innerHTML = icon(showStop ? 'stop' : 'send');
      this.sendBtn.setAttribute('aria-label', showStop ? 'Stop' : 'Send');
      this.sendBtn.title = showStop ? 'Stop' : 'Send';
    }
    let disabled = this.disabled || !this.ready;
    if (!disabled && wantsStop) disabled = !canStop;
    else if (!disabled && !showStop) disabled = !hasContent;
    this.sendBtn.disabled = disabled || this.pendingFiles > 0 || !!problem;
    if (this.opts.onChange) this.opts.onChange();
  }

  dispose() {
    this.disposed = true;
    this.resizeObserver?.disconnect();
    if (this.resizeFrame != null) globalThis.cancelAnimationFrame?.(this.resizeFrame);
    globalThis.removeEventListener?.('resize', this._onResize);
    this.slash.dispose();
    if (this.input) {
      this.input.removeEventListener('input', this._onInput);
      this.input.removeEventListener('keydown', this._onKeyDown);
    }
    if (this.sendBtn) this.sendBtn.removeEventListener('click', this._onSendClick);
    if (this.attachBtn) this.attachBtn.removeEventListener('click', this._onAttachClick);
    if (this.fileInput) this.fileInput.removeEventListener('change', this._onFilesChange);
    if (this.modeSelect) this.modeSelect.removeEventListener('change', this._onModeChange);
    if (this.modelSelect) this.modelSelect.removeEventListener('change', this._onModelChange);
    if (this.effortSelect) this.effortSelect.removeEventListener('change', this._onEffortChange);
    this.pausePreviews(true);
    this.revokeImages();
    this.images = [];
  }

  isBusy() {
    return !!(this.opts.getBusy && this.opts.getBusy());
  }

  hasContent() {
    return !!(this.input && this.input.value.trim()) || this.images.length > 0;
  }

  canSend() {
    return this.ready && !this.disabled && this.pendingFiles === 0 && this.hasContent() && !this.attachmentProblem();
  }

  emitSend() {
    if (!this.canSend()) return;
    const text = this.input ? this.input.value.trim() : '';
    this.opts.onSend?.(text, this.getImages(), this.getModelSelection());
  }

  autosize() {
    if (this.disposed || !this.input) return;
    this.input.style.height = 'auto';
    const height = this.input.scrollHeight;
    this.input.style.height = Math.min(height, MAX_TEXTAREA_HEIGHT) + 'px';
    if (height === 0 && this.resizeFrame == null && globalThis.requestAnimationFrame) {
      this.resizeFrame = globalThis.requestAnimationFrame(() => {
        this.autosize();
        this.resizeFrame = null;
      });
    }
  }

  pausePreviews(release = false) {
    for (const player of this.attachRow?.querySelectorAll?.('audio,video') || []) {
      player.pause();
      if (release) {
        player.removeAttribute('src');
        player.load();
      }
    }
  }

  renderAttachRow() {
    if (!this.attachRow) return;
    this.pausePreviews(true);
    this.attachRow.textContent = '';
    this.attachRow.hidden = this.images.length === 0;
    for (const item of this.images) {
      const thumb = document.createElement('div');
      thumb.className = 'attach-thumb';
      if (item.blob) {
        thumb.className += ' attach-media';
        const label = document.createElement('span');
        label.className = 'attach-name';
        label.title = label.textContent = item.fileName;
        const player = document.createElement(item.mimeType.startsWith('audio/') ? 'audio' : 'video');
        player.controls = true;
        player.playsInline = true;
        player.preload = 'metadata';
        player.setAttribute('aria-label', `Preview ${item.fileName}`);
        player.addEventListener('error', () => { label.textContent = `Preview unavailable: ${item.fileName}`; });
        player.src = item.previewUrl;
        thumb.append(label, player);
      } else {
        const img = new Image();
        img.alt = '';
        img.src = item.previewUrl;
        thumb.appendChild(img);
      }
      const remove = document.createElement('button');
      remove.type = 'button';
      remove.className = 'attach-remove';
      remove.disabled = this.disabled;
      remove.setAttribute('aria-label', `Remove ${item.fileName || 'attachment'}`);
      remove.innerHTML = icon('close');
      remove.addEventListener('click', () => this.removeImage(item));
      thumb.appendChild(remove);
      this.attachRow.appendChild(thumb);
    }
  }

  removeImage(image) {
    const index = this.images.indexOf(image);
    if (this.disabled || index < 0) return;
    this.fileError = '';
    this.images.splice(index, 1);
    revokeUrl(image.previewUrl);
    this.renderAttachRow();
    this.update();
  }

  revokeImages() {
    this.fileGeneration++;
    this.pendingFiles = 0;
    this.fileError = '';
    for (const image of this.images) revokeUrl(image.previewUrl);
  }

  async addFile(file) {
    if (this.disabled || this.disposed || !file) return;
    const generation = this.fileGeneration;
    this.pendingFiles++;
    this.update();
    try {
      if (this.images.length >= MAX_ATTACHMENTS) throw new Error(`Attach up to ${MAX_ATTACHMENTS} files per message.`);
      let item, preview;
      if (String(file.type).startsWith('image/')) {
        preview = await downscaleImage(file);
        item = { mimeType: 'image/jpeg', base64Data: await blobToBase64(preview) };
      } else {
        item = mediaAttachment(file.name, file.type, file);
        preview = file;
      }
      if (this.disposed || generation !== this.fileGeneration) return;
      const error = this.attachmentProblem([...this.images, item]);
      if (error) throw new Error(error);
      this.images.push({ ...item, previewUrl: URL.createObjectURL(preview) });
      this.renderAttachRow();
    } catch (error) {
      if (generation === this.fileGeneration) this.fileError = error?.message || 'Cannot read this attachment.';
    } finally {
      if (generation === this.fileGeneration) {
        this.pendingFiles--;
        this.update();
      }
    }
  }
}

function desktopKeyboard() {
  return matchMedia('(pointer: fine)').matches && window.innerWidth >= 700;
}

function revokeUrl(url) {
  if (url) URL.revokeObjectURL(url);
}

function base64ToBlob(base64Data, mimeType) {
  const raw = String(base64Data || '');
  const body = raw.includes(',') ? raw.slice(raw.indexOf(',') + 1) : raw;
  const binary = atob(body);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
  return new Blob([bytes], { type: mimeType || 'image/jpeg' });
}

export function downscaleImage(file) {
  return loadImage(file).then(img => {
    const scale = Math.min(1, MAX_IMAGE_EDGE / Math.max(img.width, img.height));
    const w = Math.max(1, Math.round(img.width * scale));
    const h = Math.max(1, Math.round(img.height * scale));
    const canvas = document.createElement('canvas');
    canvas.width = w;
    canvas.height = h;
    canvas.getContext('2d').drawImage(img, 0, 0, w, h);
    return new Promise((resolve, reject) => {
      canvas.toBlob(blob => {
        if (blob) resolve(blob);
        else reject(new Error('encode failed'));
      }, 'image/jpeg', JPEG_QUALITY);
    });
  });
}

function loadImage(file) {
  if (window.createImageBitmap) {
    return createImageBitmap(file, { imageOrientation: 'from-image' })
      .catch(() => loadViaElement(file));
  }
  return loadViaElement(file);
}

function loadViaElement(file) {
  return new Promise((resolve, reject) => {
    const url = URL.createObjectURL(file);
    const img = new Image();
    img.onload = () => {
      resolve(img);
      setTimeout(() => URL.revokeObjectURL(url), 5000);
    };
    img.onerror = () => {
      URL.revokeObjectURL(url);
      reject(new Error('decode failed'));
    };
    img.src = url;
  });
}

export function blobToBase64(blob) {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result).split(',')[1] || '');
    reader.onerror = () => reject(reader.error);
    reader.readAsDataURL(blob);
  });
}
