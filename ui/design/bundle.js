/* @ds-bundle: {"format":4,"namespace":"AGDV","components":[{"name":"Button"},{"name":"IconButton"},{"name":"Badge"},{"name":"Tag"},{"name":"Card"},{"name":"Avatar"},{"name":"Input"},{"name":"Switch"},{"name":"Tabs"},{"name":"Divider"},{"name":"BrandMark"},{"name":"EyebrowLabel"},{"name":"SquiggleUnderline"},{"name":"DotField"},{"name":"GDNoteCard"}]} */
(function () {
  var React = window.React;
  var h = React.createElement;

  function cx() {
    var out = [];
    for (var i = 0; i < arguments.length; i++) if (arguments[i]) out.push(arguments[i]);
    return out.join(' ');
  }
  function omit(obj, keys) {
    var o = {};
    for (var k in obj) if (Object.prototype.hasOwnProperty.call(obj, k) && keys.indexOf(k) < 0) o[k] = obj[k];
    return o;
  }

  function Button(props) {
    var variant = props.variant || 'primary';
    var size = props.size || 'md';
    var Tag = props.as || 'button';
    var rest = omit(props, ['variant', 'size', 'as', 'glow', 'className', 'children']);
    if (Tag === 'button' && rest.type == null) rest.type = 'button';
    rest.className = cx('agdv-btn', 'agdv-btn--' + variant, size !== 'md' && 'agdv-btn--' + size, props.glow && 'agdv-btn--glow', props.className);
    return h(Tag, rest, props.children);
  }

  function IconButton(props) {
    var rest = omit(props, ['label', 'solid', 'className', 'children', 'variant']);
    rest.type = rest.type || 'button';
    rest['aria-label'] = props.label;
    rest.title = props.label;
    rest.className = cx('agdv-btn', 'agdv-btn--icon', 'agdv-btn--' + (props.variant || (props.solid ? 'primary' : 'ghost')), props.className);
    return h('button', rest, props.children);
  }

  function Badge(props) {
    var rest = omit(props, ['tone', 'className', 'children']);
    rest.className = cx('agdv-badge', 'agdv-badge--' + (props.tone || 'accent'), props.className);
    return h('span', rest, props.children);
  }

  var TAG_COLORS = ['amber', 'pink', 'teal', 'periwinkle', 'cream', 'lavender', 'structure', 'terracotta', 'moss'];
  function Tag(props) {
    var rest = omit(props, ['active', 'color', 'filled', 'className', 'children', 'style']);
    var interactive = !!props.onClick;
    var known = props.color && TAG_COLORS.indexOf(props.color) >= 0;
    var filled = known && props.filled;
    rest.className = cx('agdv-tag', interactive && 'agdv-tag--interactive', props.active && 'agdv-tag--active', filled && 'agdv-tag--filled', props.className);
    rest.style = Object.assign({}, filled ? { background: 'var(--color-tag-' + props.color + ')', color: 'var(--on-tag-' + props.color + ')' } : null, props.style);
    if (interactive) { rest.role = rest.role || 'button'; rest.tabIndex = rest.tabIndex == null ? 0 : rest.tabIndex; }
    var dot = known && !filled
      ? h('span', { className: 'agdv-tag__dot', style: { background: 'var(--color-tag-' + props.color + ')' }, 'aria-hidden': 'true' })
      : null;
    return h('span', rest, dot, props.children);
  }

  function Card(props) {
    var tone = props.tone || 'surface';
    var rest = omit(props, ['tone', 'raised', 'dots', 'padding', 'className', 'children', 'style']);
    rest.className = cx('agdv-card', tone === 'panel' && 'agdv-card--panel', tone === 'brand' && 'agdv-card--brand', tone === 'brand' && props.raised && 'agdv-card--raised', props.dots && 'agdv-dots', props.className);
    rest.style = Object.assign({}, props.padding != null ? { padding: props.padding } : null, props.style);
    return h('div', rest, props.children);
  }

  function Avatar(props) {
    var size = props.size || 48;
    var rest = omit(props, ['src', 'alt', 'initials', 'size', 'ring', 'className', 'style']);
    rest.className = cx('agdv-avatar', props.ring && 'agdv-avatar--ring', props.className);
    rest.style = Object.assign({ width: size, height: size, fontSize: Math.round(size * 0.36) }, props.style);
    return h('span', rest, props.src ? h('img', { src: props.src, alt: props.alt || '' }) : (props.initials || '?'));
  }

  var uid = 0;
  function Input(props) {
    var idRef = React.useRef(null);
    if (idRef.current == null) idRef.current = props.id || 'agdv-in-' + (++uid);
    var fid = idRef.current;
    var rest = omit(props, ['label', 'hint', 'error', 'id', 'className']);
    rest.id = fid;
    rest.className = cx('agdv-input', props.className);
    if (props.error) rest['aria-invalid'] = 'true';
    var hint = props.error || props.hint;
    if (hint) rest['aria-describedby'] = fid + '-hint';
    return h('div', { className: 'agdv-field' },
      props.label ? h('label', { className: 'agdv-field__label', htmlFor: fid }, props.label) : null,
      h('input', rest),
      hint ? h('span', { id: fid + '-hint', className: cx('agdv-field__hint', props.error && 'agdv-field__hint--error') }, hint) : null);
  }

  function Switch(props) {
    var checked = !!props.checked;
    var rest = omit(props, ['checked', 'onChange', 'className']);
    rest.type = 'button';
    rest.role = 'switch';
    rest['aria-checked'] = checked ? 'true' : 'false';
    rest.className = cx('agdv-switch', props.className);
    rest.onClick = function () { if (!props.disabled && props.onChange) props.onChange(!checked); };
    return h('button', rest, h('span', { className: 'agdv-switch__thumb' }));
  }

  function Tabs(props) {
    var items = props.items || [];
    return h('div', { className: cx('agdv-tabs', props.className), role: 'tablist' },
      items.map(function (it) {
        var active = it.id === props.value;
        return h('button', {
          key: it.id, type: 'button', role: 'tab', className: 'agdv-tab',
          'aria-selected': active ? 'true' : 'false', tabIndex: active ? 0 : -1,
          onClick: function () { if (props.onChange) props.onChange(it.id); }
        }, it.label);
      }));
  }

  function Divider(props) {
    var tone = props.tone || 'soft';
    var rest = omit(props, ['tone', 'className']);
    rest.className = cx('agdv-divider', tone !== 'soft' && 'agdv-divider--' + tone, props.className);
    return h('hr', rest);
  }

  function BrandMark(props) {
    var rest = omit(props, ['size', 'inline', 'className', 'style']);
    rest.className = cx('agdv-mark', props.inline && 'agdv-mark--inline', props.className);
    rest.style = Object.assign({ fontSize: props.size || 28 }, props.style);
    rest['aria-label'] = rest['aria-label'] || 'GD View';
    return h('span', rest, h('span', { className: 'agdv-mark__gd' }, 'GD'), h('span', { className: 'agdv-mark__view' }, 'View'));
  }

  function EyebrowLabel(props) {
    var rest = omit(props, ['underline', 'className', 'children']);
    rest.className = cx('agdv-eyebrow', props.className);
    return h('span', rest,
      h('span', { className: 'agdv-eyebrow__text' }, props.children),
      props.underline ? h('span', { className: 'agdv-eyebrow__bar', 'aria-hidden': 'true' }) : null);
  }

  function SquiggleUnderline(props) {
    var thickness = props.thickness == null ? 7 : props.thickness;
    var gap = props.gap == null ? -6 : props.gap;
    var rest = omit(props, ['thickness', 'gap', 'className', 'children']);
    rest.className = cx('agdv-squiggle', props.className);
    return h('span', rest, props.children,
      h('span', { className: 'agdv-squiggle__line', 'aria-hidden': 'true', style: { bottom: gap, height: thickness } }));
  }

  function DotField(props) {
    var rest = omit(props, ['accent', 'className', 'children']);
    rest['data-accent'] = props.accent || 'amber';
    rest.className = cx('agdv-dotfield', 'agdv-dots', props.className);
    return h('div', rest, props.children);
  }

  function GDNoteCard(props) {
    var ratio = props.ratio === 'square' ? 'square' : 'landscape';
    var headline = props.headline || '';
    var headEl = headline;
    if (typeof headline === 'string' && props.emphasis && headline.indexOf(props.emphasis) >= 0) {
      var i = headline.indexOf(props.emphasis);
      headEl = [headline.slice(0, i), h(SquiggleUnderline, { key: 'sq' }, props.emphasis), headline.slice(i + props.emphasis.length)];
    }
    var rest = omit(props, ['series', 'headline', 'emphasis', 'question', 'illustration', 'accent', 'ratio', 'className']);
    rest['data-accent'] = props.accent || 'amber';
    rest.className = cx('agdv-note', 'agdv-note--' + ratio, 'agdv-dots', props.className);
    return h('div', rest,
      h('div', { className: 'agdv-note__head' },
        h(BrandMark, { size: ratio === 'square' ? 30 : 26 }),
        h(EyebrowLabel, { underline: true, style: { alignItems: 'flex-end' } }, props.series || 'GD NOTES #1')),
      h('div', { className: 'agdv-note__body' },
        h('div', { className: 'agdv-note__headline' }, headEl),
        props.illustration ? h('div', { className: 'agdv-note__art' }, props.illustration) : null),
      props.question ? h('div', { className: 'agdv-note__foot' },
        h('hr', { className: 'agdv-note__rule' }),
        h('div', { className: 'agdv-note__question' }, props.question)) : null);
  }

  window.AGDV = {
    Button: Button, IconButton: IconButton, Badge: Badge, Tag: Tag, Card: Card, Avatar: Avatar,
    Input: Input, Switch: Switch, Tabs: Tabs, Divider: Divider,
    BrandMark: BrandMark, EyebrowLabel: EyebrowLabel, SquiggleUnderline: SquiggleUnderline,
    DotField: DotField, GDNoteCard: GDNoteCard
  };
})();