const buttons = 'button, input:is([type=button],[type=submit],[type=reset]), [role=button], a.remote-button, a[role=menuitem], summary';
const icons = 'svg, img, [data-button-icon]';
const cornerLoss = 1 - Math.PI / 4;
const startProperty = '--optical-padding-start';
const endProperty = '--optical-padding-end';
const gapProperty = '--optical-column-gap';
const number = value => parseFloat(value) || 0;
const pixels = value => `${value.toFixed(4)}px`;

function resolveRadius(value, size) {
  // Computed mixed radii can still contain percentages, e.g. calc(50% - 2px).
  return Math.max(0, [...value.matchAll(/([+-]?\s*(?:\d*\.)?\d+)(px|%)/g)]
    .reduce((sum, [, amount, unit]) => sum + number(amount.replace(/\s/g, '')) * (unit === '%' ? size / 100 : 1), 0));
}

function radius(value, width, height) {
  const [x, y = x] = value.match(/(?:[^\s(]+\([^)]*\)|[^\s]+)/g);
  return [resolveRadius(x, width), resolveRadius(y, height)];
}

function cornerAreas(style, width, height) {
  const [topLeft, topRight, bottomRight, bottomLeft] = [
    style.borderTopLeftRadius, style.borderTopRightRadius,
    style.borderBottomRightRadius, style.borderBottomLeftRadius,
  ].map(value => radius(value, width, height));
  // CSS uses one scale for all four corners, including elliptical corners.
  const scale = Math.min(1,
    width / (topLeft[0] + topRight[0]), width / (bottomLeft[0] + bottomRight[0]),
    height / (topLeft[1] + bottomLeft[1]), height / (topRight[1] + bottomRight[1]));
  const area = ([x, y]) => cornerLoss * x * y * scale ** 2;
  const left = area(topLeft) + area(bottomLeft);
  const right = area(topRight) + area(bottomRight);
  return style.direction === 'rtl' ? [right, left] : [left, right];
}

function dimensions(button, style = getComputedStyle(button)) {
  const contentBox = style.boxSizing === 'content-box';
  const horizontalBorder = number(style.borderLeftWidth) + number(style.borderRightWidth);
  const verticalBorder = number(style.borderTopWidth) + number(style.borderBottomWidth);
  const width = style.width.endsWith('px')
    ? number(style.width) + (contentBox ? number(style.paddingLeft) + number(style.paddingRight) + horizontalBorder : 0)
    : button.offsetWidth;
  const height = style.height.endsWith('px')
    ? number(style.height) + (contentBox ? number(style.paddingTop) + number(style.paddingBottom) + verticalBorder : 0)
    : button.offsetHeight;
  return {width, height, innerHeight: height - verticalBorder};
}

function visibleContent(element) {
  return [...element.childNodes].filter(node => {
    if (node.nodeType === Node.TEXT_NODE) return node.textContent.trim();
    if (!(node instanceof Element)) return false;
    const child = getComputedStyle(node);
    return child.display !== 'none' && child.visibility !== 'hidden' && !['absolute', 'fixed'].includes(child.position);
  });
}

function iconElement(node) {
  if (!(node instanceof Element)) return null;
  if (node.matches(icons)) return node;
  const children = visibleContent(node);
  return children.length === 1 ? iconElement(children[0]) : null;
}

function measure(button) {
  const style = getComputedStyle(button);
  if (!button.getClientRects().length || style.writingMode !== 'horizontal-tb') return;
  const content = visibleContent(button).map(iconElement);
  // Icon-only controls use their own centering and hit area.
  if (!(button instanceof HTMLInputElement) && content.every(Boolean)) return;
  const box = dimensions(button, style);
  if (box.width <= 0 || box.innerHeight <= 0) return;
  const start = number(style.paddingInlineStart);
  const end = number(style.paddingInlineEnd);
  let startIcon = 0;
  let endIcon = 0;
  let gap = '';
  if (style.display.includes('flex') && style.flexDirection.startsWith('row')) {
    const iconSize = node => {
      if (!node) return 0;
      const icon = getComputedStyle(node);
      const size = number(icon.width);
      return Math.abs(size - number(icon.height)) < 0.1 ? size : 0;
    };
    const reversed = style.flexDirection === 'row-reverse';
    startIcon = iconSize(reversed ? content.at(-1) : content[0]);
    endIcon = iconSize(reversed ? content[0] : content.at(-1));
    if (startIcon || endIcon) {
      const base = Math.max(startIcon ? start : 0, endIcon ? end : 0);
      const currentGap = style.columnGap === 'normal' ? '0px' : style.columnGap;
      gap = `max(${currentGap}, calc(${base}px - (1lh - 1cap) / 2))`;
    }
  }
  return {
    box,
    spacing({width, height, innerHeight}) {
      const [areaStart, areaEnd] = cornerAreas(style, width, height);
      const paddingStart = startIcon ? Math.max(0, (innerHeight - startIcon) / 2) : start + areaStart / innerHeight;
      const paddingEnd = endIcon ? Math.max(0, (innerHeight - endIcon) / 2) : end + areaEnd / innerHeight;
      return [paddingStart === start ? '' : pixels(paddingStart), paddingEnd === end ? '' : pixels(paddingEnd), gap];
    },
  };
}

function apply(button, spacing = []) {
  [startProperty, endProperty, gapProperty].forEach((property, index) => {
    const value = spacing[index] || '';
    if (button.style.getPropertyValue(property) !== value) {
      if (value) button.style.setProperty(property, value);
      else button.style.removeProperty(property);
    }
  });
}

export function installOpticalButtons() {
  // A separate sheet lets a single switch restore the complete author cascade,
  // including local shorthands and pseudo-classes, before the next batch read.
  const corrections = new CSSStyleSheet();
  corrections.replaceSync(`
    :is(${buttons})[style*="${startProperty}:"] { padding-inline-start: var(${startProperty}) !important; }
    :is(${buttons})[style*="${endProperty}:"] { padding-inline-end: var(${endProperty}) !important; }
    :is(${buttons})[style*="${gapProperty}:"] { column-gap: var(${gapProperty}) !important; }
  `);
  document.adoptedStyleSheets = [...document.adoptedStyleSheets, corrections];

  let observed = new Set();
  let frame = 0;
  function schedule() {
    if (!frame) frame = requestAnimationFrame(update);
  }
  const sizes = new ResizeObserver(schedule);
  const changes = new MutationObserver(records => {
    if (records.some(({target}) => {
      const element = target instanceof Element ? target : target.parentElement;
      return element?.closest(`${buttons}, head, details, dialog`) || element?.querySelector(buttons);
    })) schedule();
  });

  function update() {
    frame = 0;
    const current = new Set(document.querySelectorAll(buttons));
    for (const button of observed) {
      if (!current.has(button)) sizes.unobserve(button);
    }
    for (const button of current) {
      if (!observed.has(button)) sizes.observe(button, {box: 'border-box'});
    }
    observed = current;

    corrections.disabled = true;
    let measured = [...current].map(button => {
      const geometry = measure(button);
      return {button, geometry, box: geometry?.box, spacing: geometry?.spacing(geometry.box)};
    });
    for (const {button, spacing} of measured) apply(button, spacing);
    corrections.disabled = false;
    measured = measured.filter(({spacing}) => spacing?.some(Boolean));
    // Padding can reflow a long label or change the used radii of a narrow pill.
    // Keep the original insets and bound the extra work near a wrap threshold.
    for (let pass = 0; pass < 2 && measured.length; pass++) {
      measured = measured.flatMap(({button, geometry, box, spacing}) => {
        const nextBox = dimensions(button);
        if (nextBox.innerHeight <= 0 ||
            (Math.abs(nextBox.width - box.width) < 0.02 && Math.abs(nextBox.height - box.height) < 0.02)) return [];
        const next = geometry.spacing(nextBox);
        return next.some((value, index) => value !== spacing[index])
          ? [{button, geometry, box: nextBox, spacing: next}] : [];
      });
      for (const {button, spacing} of measured) apply(button, spacing);
    }
    changes.takeRecords();
  }

  changes.observe(document.documentElement, {subtree: true, childList: true, attributes: true, characterData: true});
  for (const event of ['resize', 'pageshow', 'keydown', 'keyup', 'pointerdown', 'pointerup', 'pointercancel']) {
    window.addEventListener(event, schedule);
  }
  for (const event of ['focusin', 'focusout', 'toggle', 'load', 'change']) document.addEventListener(event, schedule, true);
  document.addEventListener('transitionend', event => {
    if (/^(padding|border|gap|column-gap|font|line-height)/.test(event.propertyName)) schedule();
  });
  for (const event of ['pointerover', 'pointerout']) {
    document.addEventListener(event, ({target, relatedTarget}) => {
      if (target.closest?.(buttons) !== relatedTarget?.closest?.(buttons)) schedule();
    });
  }
  for (const query of ['(prefers-color-scheme: dark)', '(forced-colors: active)']) {
    matchMedia(query).addEventListener('change', schedule);
  }
  document.fonts.ready.then(schedule);
  document.fonts.addEventListener('loadingdone', schedule);
  schedule();
}
