'use strict';

/**
 * 找出「把資料放進 HTML 卻沒有轉義」的位置。給一致性規則 R49 用（html-output-escaping.test.js）。
 *
 * 為什麼用語法樹：`<td>${x}</td>` 安不安全，要看 x 從哪裡來——迴圈索引、程式內的常數、
 * 已經組好的 HTML 片段都不用轉義，API 回傳的名稱要。用名稱猜會兩頭錯，所以追到宣告的地方。
 *
 * 判斷方式：凡是組成 HTML 的字串（字面含標籤的樣板字串、`+` 相加的字串）與直接寫進 innerHTML 的值，
 * 裡面每一段都要「證明得出來安全」，證明不了的一律要用 escHtml 包起來。證明得出來的有：
 *   常數、數字與日期格式化、索引、比較結果、資源字串（參數也要安全）、escHtml／optionsHtml 的結果、
 *   已消毒的 HTML（DOMPurify.sanitize）、同檔變數與函式（一路追到它的來源）。
 */

const fs = require('fs');
const path = require('path');
const { parse } = require('@babel/parser');
const traverse = require('@babel/traverse').default;

const REPO = path.resolve(__dirname, '..', '..', '..', '..');

// ── Razor → JS：每個 Razor 片段換成同長度的識別字，位置與行號都不變 ─────────────────────

const BLOCK_KEYWORDS = new Set(['foreach', 'for', 'if', 'while', 'switch', 'using', 'lock', 'try', 'do', 'section', 'functions']);
const isWord = c => c !== undefined && /[\p{L}\p{N}_]/u.test(c);
const blank = s => s.replace(/[^\n]/g, ' ');

function endOfWord(s, i) { while (i < s.length && isWord(s[i])) i++; return i; }
function skipSpaces(s, i) { while (i < s.length && /\s/.test(s[i])) i++; return i; }

function skipCSharpString(s, i) {
    const quote = s[i];
    const verbatim = quote === '"' && (s[i - 1] === '@' || (s[i - 1] === '$' && s[i - 2] === '@'));
    for (i++; i < s.length; i++) {
        if (!verbatim && s[i] === '\\') { i++; continue; }
        if (s[i] !== quote) continue;
        if (verbatim && s[i + 1] === quote) { i++; continue; }
        return i + 1;
    }
    return i;
}

/** s[i] 是左括號；回傳配對右括號之後的位置，中間的 C# 字串整段略過。 */
function skipBalanced(s, i) {
    let depth = 0;
    while (i < s.length) {
        const c = s[i];
        if (c === '"' || c === "'") { i = skipCSharpString(s, i); continue; }
        if ('([{'.includes(c)) depth++;
        else if (')]}'.includes(c)) depth--;
        i++;
        if (depth === 0) break;
    }
    return i;
}

/**
 * 回傳 { js, razor }：js 是可以交給 JS 剖析器的程式，razor 以位置對應原本的 Razor 運算式。
 * 只處理專案實際用到的寫法；其他寫法剖析會失敗，由呼叫端回報，不會被當成沒有問題。
 */
function razorToJs(source) {
    const razor = new Map();
    let js = '';
    let i = 0;
    const put = (end, expression) => {
        if (expression === undefined) js += blank(source.slice(i, end));
        else {
            razor.set(i, expression);
            // 運算式可能跨行：第一行換成識別字，其餘留白，行號才不會跑掉
            const text = source.slice(i, end);
            const firstLine = text.split('\n', 1)[0];
            js += '$' + '_'.repeat(firstLine.length - 1) + blank(text.slice(firstLine.length));
        }
        i = end;
    };

    while (i < source.length) {
        const c = source[i];
        if (source.startsWith('<text>', i)) { put(i + 6); continue; }
        if (source.startsWith('</text>', i)) { put(i + 7); continue; }
        if (c !== '@' || isWord(source[i - 1])) { js += c; i++; continue; }

        const next = source[i + 1];
        if (next === '@') { js += '__'; i += 2; continue; }
        if (next === ':') { put(i + 2); continue; }
        if (next === '{') { put(skipBalanced(source, i + 1)); continue; }
        if (next === '(') { const end = skipBalanced(source, i + 1); put(end, source.slice(i + 1, end)); continue; }
        if (!isWord(next) || /\d/.test(next)) { js += c; i++; continue; }

        let end = endOfWord(source, i + 1);
        const word = source.slice(i + 1, end);
        if (BLOCK_KEYWORDS.has(word)) {   // 標頭拿掉、{ 主體 } 留著，就是一段合法的 JS 區塊
            let j = skipSpaces(source, end);
            if (source[j] === '(') j = skipBalanced(source, j);
            put(j);
            continue;
        }
        if (word === 'await') end = endOfWord(source, skipSpaces(source, end));
        for (;;) {
            if (source[end] === '(' || source[end] === '[') { end = skipBalanced(source, end); continue; }
            const dot = source[end] === '?' ? end + 1 : end;
            if (source[dot] === '.' && isWord(source[dot + 1])) { end = endOfWord(source, dot + 1); continue; }
            break;
        }
        put(end, source.slice(i + 1, end));
    }
    return { js, razor };
}

/** 取出 .cshtml 裡每一段沒有 src 的 script，其餘內容換成空白（位置不變）。 */
function scriptsOf(cshtml) {
    const s = cshtml.replace(/@\*[\s\S]*?\*@/g, blank);
    const found = [];
    const open = /<script\b/gi;
    for (let m; (m = open.exec(s));) {
        let i = m.index + m[0].length;
        let quote = null;
        while (i < s.length) {
            if (s[i] === '@' && s[i + 1] === '(') { i = skipBalanced(s, i + 1); continue; }
            const c = s[i++];
            if (quote) { if (c === quote) quote = null; }
            else if (c === '"' || c === "'") quote = c;
            else if (c === '>') break;
        }
        const tag = s.slice(m.index, i);
        const end = s.toLowerCase().indexOf('</script', i);
        const stop = end < 0 ? s.length : end;
        open.lastIndex = stop;
        if (/\ssrc\s*=/i.test(tag) || /type\s*=\s*["'](?:application\/json|text\/template)/i.test(tag)) continue;
        found.push(blank(s.slice(0, i)) + s.slice(i, stop));
    }
    return found;
}

// ── 安全判斷 ─────────────────────────────────────────────────────────────────

const TAG = /<\/?[a-z!]/i;
const ENTITY = /&(?:[a-z]+|#\d+);/i;

/** 結果一定不含標記：轉義、數字、編碼。 */
const SAFE_FUNCTIONS = new Set(['escHtml', 'optionsHtml', 'Number', 'parseInt', 'parseFloat', 'Boolean', 'isNaN',
    'encodeURIComponent', 'roundHalfAway', 'currencyDp', 'currencyStepOf', 'uomStepOf']);
/** 資源字串：文字由我們提供，帶進去的參數不是，所以參數要安全。 */
const RESOURCE_FUNCTIONS = new Set(['t', 'tf']);
/** 接在數字或日期後面的格式化。字串沒有理由呼叫它們。 */
const FORMAT_METHODS = new Set(['toFixed', 'toPrecision', 'toLocaleString', 'toLocaleDateString', 'toLocaleTimeString',
    'toISOString', 'getTime', 'getFullYear', 'getMonth', 'getDate', 'getDay', 'getHours', 'getMinutes', 'getSeconds',
    'indexOf', 'findIndex', 'includes', 'some', 'every', 'has', 'startsWith', 'endsWith', 'test']);
/** 內容來自接收者（與參數）的字串／陣列方法。 */
const PASS_THROUGH_METHODS = new Set(['trim', 'slice', 'substring', 'substr', 'padStart', 'padEnd', 'toUpperCase',
    'toLowerCase', 'replace', 'replaceAll', 'split', 'filter', 'sort', 'reverse', 'concat', 'repeat', 'toString',
    'charAt', 'at', 'join', 'flat']);
const INDEX_CALLBACKS = new Set(['map', 'forEach', 'filter', 'some', 'every', 'find', 'findIndex', 'flatMap', 'from']);
const NUMERIC_PROPERTIES = new Set(['length', 'size', 'rowIndex', 'childElementCount', 'selectedIndex']);

const isFunction = node => node && /Function/.test(node.type);
/** a.b 或 a['b'] 的 b；不是成員存取就回 null。 */
const propName = m => !m?.property ? null
    : (!m.computed && m.property.type === 'Identifier') ? m.property.name
    : m.property.type === 'StringLiteral' ? m.property.value : null;

/** `+` 相加的每一段。 */
const operands = p => p.isBinaryExpression({ operator: '+' })
    ? [...operands(p.get('left')), ...operands(p.get('right'))] : [p];
/** 字面就含標籤的字串。 */
const isMarkup = p => p.isTemplateLiteral() ? p.node.quasis.some(q => TAG.test(q.value.raw))
    : p.isBinaryExpression({ operator: '+' }) && operands(p).some(x => x.isStringLiteral() && TAG.test(x.node.value));

class Analyzer {
    /**
     * @param unit parseUnits 的結果；unit.shared＝共用腳本，別的檔案也會呼叫它的函式
     * @param globals 共用腳本定義的全域函式：名稱 → { path, analyzer }
     */
    constructor(unit, globals) {
        this.ast = unit.ast;
        this.razor = unit.razor;
        this.shared = unit.shared;
        this.globals = globals;
        this.active = new Set();   // 正在追的宣告，避免互相呼叫時無限遞迴
        this.passed = new Map();   // 正在追的函式 → 這次呼叫的每個參數安不安全
    }

    /** 這個值會不會帶進沒轉義的資料；回傳要處理的節點，空陣列＝證明得出來安全。 */
    unsafe(p) {
        const n = p.node;
        if (!n) return [];
        switch (n.type) {
            case 'StringLiteral': case 'NumericLiteral': case 'BooleanLiteral': case 'NullLiteral':
            case 'BigIntLiteral': case 'UnaryExpression': case 'UpdateExpression':
                return [];
            case 'TemplateLiteral':   // 含標籤的字串 violations() 會逐段檢查，不重複回報
                return isMarkup(p) ? [] : p.get('expressions').flatMap(e => this.unsafe(e));
            case 'ConditionalExpression':
                return [...this.unsafe(p.get('consequent')), ...this.unsafe(p.get('alternate'))];
            case 'LogicalExpression':
                return n.operator === '&&' ? this.unsafe(p.get('right'))
                    : [...this.unsafe(p.get('left')), ...this.unsafe(p.get('right'))];
            case 'BinaryExpression':
                return n.operator !== '+' || isMarkup(p) ? [] : [...this.unsafe(p.get('left')), ...this.unsafe(p.get('right'))];
            case 'ParenthesizedExpression': return this.unsafe(p.get('expression'));
            case 'AwaitExpression': return this.unsafe(p.get('argument'));
            case 'AssignmentExpression': return this.unsafe(p.get('right'));
            case 'SequenceExpression': return this.unsafe(p.get('expressions').at(-1));
            case 'SpreadElement': return this.unsafe(p.get('argument'));
            case 'ArrayExpression': return p.get('elements').flatMap(e => this.unsafe(e));
            case 'ObjectExpression':
                return p.get('properties').flatMap(x => x.isObjectProperty() ? this.unsafe(x.get('value')) : [x]);
            case 'Identifier': return this.identifier(p);
            case 'MemberExpression': case 'OptionalMemberExpression': return this.member(p);
            case 'CallExpression': case 'OptionalCallExpression': return this.call(p);
            default: return [p];
        }
    }

    member(p) {
        const name = propName(p.node);
        if (NUMERIC_PROPERTIES.has(name)) return [];
        // 從 DOM 讀回來再放回去（按鈕「處理中」還原）：內容本來就在畫面上
        if (name === 'innerHTML' || name === 'outerHTML' || this.savedMarkup(p)) return [];
        const values = this.tableValues(p);
        if (!values) return [p];
        const found = values.flatMap(v => this.unsafe(v));
        if (!found.length) return [];
        return values.some(v => this.carriesHtml(v)) ? found : [p];
    }

    /** el.dataset.X 在同一支程式裡只由 innerHTML 存進去，再拿出來還原。 */
    savedMarkup(p) {
        const name = propName(p.node);
        if (!name || propName(p.node.object) !== 'dataset') return false;
        const written = [];
        p.scope.getProgramParent().path.traverse({
            AssignmentExpression(a) {
                const left = a.node.left;
                if (propName(left) === name && propName(left.object) === 'dataset') written.push(propName(a.node.right));
            },
        });
        return written.length > 0 && written.every(x => x === 'innerHTML');
    }

    /**
     * 程式內的對照表（MAP[x]、MAP[x].cls、opts.cls）：回傳它可能的值，看不出來就回 null。
     * 欄位名稱已知就只看那一欄，用變數查則看整張表。
     */
    tableValues(p) {
        const chain = [];
        let base = p;
        while (base.isMemberExpression() || base.isOptionalMemberExpression()) {
            chain.unshift(base.node.computed && base.node.property.type !== 'StringLiteral' ? null : propName(base.node));
            base = base.get('object');
        }
        if (!base.isIdentifier() || this.razor.has(base.node.start)) return null;
        const binding = base.scope.getBinding(base.node.name);
        if (!binding || this.active.has(binding)) return null;
        this.active.add(binding);
        try {
            let values = this.sourcesOf(binding);
            for (const key of chain) {
                if (!values) return null;
                const next = [];
                for (const v of values.flatMap(x => this.expand(x))) {
                    if (v.isNullLiteral() || v.isIdentifier({ name: 'undefined' })) continue;
                    if (v.isArrayExpression() && key === null) { next.push(...v.get('elements')); continue; }
                    if (!v.isObjectExpression() || !v.get('properties').every(x => x.isObjectProperty())) return null;
                    next.push(...v.get('properties')
                        .filter(x => key === null || (x.node.key.name ?? x.node.key.value) === key)
                        .map(x => x.get('value')));
                }
                values = next;
            }
            return values;
        } finally { this.active.delete(binding); }
    }

    /** 展開成可能的值：條件兩邊、|| 兩邊、變數、對照表、同檔函式的回傳值。看不出來的原樣留著。 */
    expand(p) {
        const all = paths => paths.flatMap(x => this.expand(x));
        if (p.isConditionalExpression()) return all([p.get('consequent'), p.get('alternate')]);
        if (p.isLogicalExpression()) return all(p.node.operator === '&&' ? [p.get('right')] : [p.get('left'), p.get('right')]);
        if (p.isParenthesizedExpression()) return all([p.get('expression')]);
        const fn = p.isCallExpression() ? this.functionOf(p.get('callee')) : null;
        const key = fn ? fn.node : p.isIdentifier() ? p.scope.getBinding(p.node.name) : p.isMemberExpression() ? p.node : null;
        if (!key || this.active.has(key)) return [p];
        this.active.add(key);
        try {
            const values = fn ? this.returnPaths(fn) : p.isIdentifier() ? this.sourcesOf(key) : this.tableValues(p);
            return values?.length ? all(values) : [p];
        } finally { this.active.delete(key); }
    }

    call(p) {
        const callee = p.get('callee');
        const args = p.get('arguments');
        if (callee.isIdentifier()) return this.callByName(p, callee, args);
        if (!callee.isMemberExpression() && !callee.isOptionalMemberExpression()) return [p];

        const object = callee.get('object');
        const method = propName(callee.node);
        const owner = object.isIdentifier() ? object.node.name
            : object.isMemberExpression() ? propName(object.node) : null;
        if (owner === 'Math' || owner === 'Number' || (owner === 'Date' && method === 'now')) return [];
        if (owner === 'DOMPurify' && method === 'sanitize') return [];
        if (owner === 'i18n' && RESOURCE_FUNCTIONS.has(method)) return args.flatMap(a => this.unsafe(a));
        if (owner === 'window') return this.globalCall(p, method, args);
        if (FORMAT_METHODS.has(method)) return [];
        if (method === 'map' || method === 'flatMap' || method === 'from') {
            const fn = args[method === 'from' ? 1 : 0];
            if (!fn) return [p];
            const resolved = isFunction(fn.node) ? fn : this.functionOf(fn);
            if (!resolved) return [p];
            const found = this.returns(resolved);
            return found.length && !this.carriesHtml(resolved) ? [p] : found;
        }
        if (PASS_THROUGH_METHODS.has(method)) {
            const carried = args.filter(a => !isFunction(a.node) && !a.isRegExpLiteral());
            const found = [...this.unsafe(object), ...(method === 'filter' ? [] : carried.flatMap(a => this.unsafe(a)))];
            if (!found.length) return [];
            // 陣列元素是在 .map 裡組成的，指到那裡；純文字則整段一起包
            return this.carriesHtml(object) ? found : [p];
        }
        return [p];
    }

    callByName(p, callee, args) {
        const name = callee.node.name;
        if (name === 'String') return args.flatMap(a => this.unsafe(a));
        const binding = p.scope.getBinding(name);
        if (!binding) return this.globalCall(p, name, args);
        // 頁面自己寫的 escHtml 不算數：只認共用的那一份
        const fn = this.functionOf(callee);
        if (!fn) return [p];
        const found = this.returns(fn, this.safety(args));
        return found.length && !this.carriesHtml(fn) ? [p] : found;
    }

    globalCall(p, name, args) {
        if (SAFE_FUNCTIONS.has(name)) return [];
        if (RESOURCE_FUNCTIONS.has(name)) return args.flatMap(a => this.unsafe(a));
        const target = this.globals.get(name);
        if (!target) return [p];
        return target.analyzer.returns(target.path, this.safety(args)).length ? [p] : [];
    }

    safety(args) { return args.map(a => this.unsafe(a).length === 0); }

    functionOf(p) {
        if (!p.isIdentifier()) return null;
        const binding = p.scope.getBinding(p.node.name);
        if (!binding || binding.constantViolations.length) return null;
        if (binding.path.isFunctionDeclaration()) return binding.path;
        if (!binding.path.isVariableDeclarator()) return null;
        const init = binding.path.get('init');
        return isFunction(init.node) ? init : null;
    }

    returnPaths(fn) {
        const body = fn.get('body');
        if (!body.isBlockStatement()) return [body];
        const found = [];
        body.traverse({
            Function(inner) { inner.skip(); },
            ReturnStatement(r) { if (r.node.argument) found.push(r.get('argument')); },
        });
        return found;
    }

    /** 函式回傳值裡不安全的部分。passed：這次呼叫的每個參數安不安全；不給就看每一個呼叫端。 */
    returns(fn, passed) {
        if (this.active.has(fn.node)) return [];
        this.active.add(fn.node);
        if (passed) this.passed.set(fn.node, passed);
        try { return this.returnPaths(fn).flatMap(r => this.unsafe(r)); }
        finally { this.active.delete(fn.node); this.passed.delete(fn.node); }
    }

    identifier(p) {
        const name = p.node.name;
        if (this.razor.has(p.node.start)) return isResourceExpression(this.razor.get(p.node.start)) ? [] : [p];
        if (name === 'undefined' || name === 'NaN' || name === 'Infinity') return [];
        const binding = p.scope.getBinding(name);
        if (!binding) return [p];
        if (this.active.has(binding)) return [];
        if (binding.kind === 'param' && !binding.constantViolations.length) {
            const passed = this.passed.get(binding.scope.path.node);
            const index = this.positionOf(binding);
            if (passed && index >= 0) {
                if (index < passed.length) return passed[index] ? [] : [p];
                const omitted = binding.scope.path.get('params')[index];   // 沒傳：undefined 或預設值
                return omitted.isAssignmentPattern() ? this.unsafe(omitted.get('right')) : [];
            }
        }
        this.active.add(binding);
        try {
            const sources = this.sourcesOf(binding);
            if (!sources) return [p];
            const found = sources.flatMap(s => this.unsafe(s));
            if (!found.length) return [];
            // 變數裡是 HTML：問題在組字串的那幾處，不是這裡；是純文字：在這裡包起來
            return sources.some(s => this.carriesHtml(s)) ? found : [p];
        } finally { this.active.delete(binding); }
    }

    /** 變數可能的值；追不到就回 null。 */
    sourcesOf(binding) {
        const declared = binding.path;
        if (binding.kind === 'param') return this.argumentsFor(binding);
        if (!declared.isVariableDeclarator() || !declared.get('id').isIdentifier()) return null;
        const loop = declared.parentPath.parentPath;
        if (loop.isForInStatement()) return null;
        if (loop.isForOfStatement() && declared.parentPath.key === 'left') return null;

        const sources = declared.node.init ? [declared.get('init')] : [];
        for (const change of binding.constantViolations) {
            if (change.isUpdateExpression()) continue;
            if (change.isVariableDeclarator() && change.get('id').isIdentifier() && !change.parentPath.parentPath.isForXStatement()) {
                if (change.node.init && change !== declared) sources.push(change.get('init'));
                continue;
            }
            if (!change.isAssignmentExpression() || !change.get('left').isIdentifier()) return null;
            sources.push(change.get('right'));
        }
        for (const ref of binding.referencePaths) {   // rows.push(`<tr>…`)
            const m = ref.parentPath;
            if (!m.isMemberExpression() || ref.key !== 'object') continue;
            if (!['push', 'unshift'].includes(propName(m.node)) || !m.parentPath.isCallExpression()) continue;
            sources.push(...m.parentPath.get('arguments'));
        }
        return sources;
    }

    /** 第幾個參數；解構的參數回 -1。 */
    positionOf(binding) {
        return binding.scope.path.node.params?.findIndex(x => x === binding.identifier
            || (x.type === 'AssignmentPattern' && x.left === binding.identifier)) ?? -1;
    }

    /** 參數的來源：map／forEach 的第二個參數是索引、第一個是陣列元素；具名函式看每一個呼叫端傳什麼。 */
    argumentsFor(binding) {
        const fn = binding.scope.path;
        if (!isFunction(fn.node)) return null;
        const index = this.positionOf(binding);
        if (index < 0) return null;

        const call = fn.parentPath;
        if (call.isCallExpression() && fn.listKey === 'arguments' && INDEX_CALLBACKS.has(propName(call.node.callee))) {
            if (index === 1) return [];
            if (index === 0 && propName(call.node.callee) !== 'from')
                return this.expand(call.get('callee').get('object'))
                    .flatMap(x => x.isArrayExpression() ? x.get('elements') : [x]);
        }

        // 共用腳本的頂層函式：呼叫端在別的檔案，這裡看不全
        if (this.shared && fn.parentPath.scope.path.isProgram()) return null;
        const id = fn.isFunctionDeclaration() ? fn.node.id
            : fn.parentPath.isVariableDeclarator() ? fn.parentPath.node.id : null;
        if (!id || id.type !== 'Identifier') return null;
        const named = fn.parentPath.scope.getBinding(id.name);
        if (!named || !named.referencePaths.length || named.constantViolations.length) return null;
        if (binding.constantViolations.some(v => !v.isAssignmentExpression())) return null;
        const sources = binding.constantViolations.map(v => v.get('right'));
        for (const ref of named.referencePaths) {
            if (!ref.parentPath.isCallExpression() || ref.key !== 'callee') return null;   // 被當成值傳出去，看不到誰會呼叫
            const arg = ref.parentPath.get('arguments')[index];
            if (arg) sources.push(arg);
        }
        const fallback = fn.get('params')[index];
        if (fallback.isAssignmentPattern()) sources.push(fallback.get('right'));
        return sources;
    }

    /** 這個值本身是不是（含有）HTML 片段。是的話不能整段轉義，只能處理裡面的資料。 */
    carriesHtml(p, seen = new Set()) {
        const n = p.node;
        if (!n || seen.has(n)) return false;
        seen.add(n);
        const any = paths => paths.some(x => this.carriesHtml(x, seen));
        const literal = text => TAG.test(text) || ENTITY.test(text);
        if (isFunction(n)) return any(this.returnPaths(p));
        switch (n.type) {
            case 'StringLiteral': return literal(n.value);
            case 'TemplateLiteral': return n.quasis.some(q => literal(q.value.raw)) || any(p.get('expressions'));
            case 'ConditionalExpression': return any([p.get('consequent'), p.get('alternate')]);
            case 'LogicalExpression': return any([p.get('left'), p.get('right')]);
            case 'BinaryExpression': return n.operator === '+' && any([p.get('left'), p.get('right')]);
            case 'ParenthesizedExpression': return any([p.get('expression')]);
            case 'AwaitExpression': case 'SpreadElement': return any([p.get('argument')]);
            case 'AssignmentExpression': return any([p.get('right')]);
            case 'ArrayExpression': return any(p.get('elements'));
            case 'ObjectExpression': return any(p.get('properties').filter(x => x.isObjectProperty()).map(x => x.get('value')));
            case 'Identifier': {
                const binding = p.scope.getBinding(n.name);
                return !!binding && any(this.sourcesOf(binding) ?? []);
            }
            case 'MemberExpression': case 'OptionalMemberExpression':
                return ['innerHTML', 'outerHTML'].includes(propName(n)) || any(this.tableValues(p) ?? []);
            case 'CallExpression': case 'OptionalCallExpression': {
                const callee = p.get('callee');
                if (callee.isIdentifier()) {
                    if (n.callee.name === 'String') return any(p.get('arguments'));
                    const fn = this.functionOf(callee);
                    if (fn) return any([fn]);
                    const shared = !p.scope.getBinding(n.callee.name) && !SAFE_FUNCTIONS.has(n.callee.name)
                        && this.globals.get(n.callee.name);
                    // 轉義過的文字含有實體，再轉義一次就會顯示成 &amp;
                    return ['escHtml', 'optionsHtml'].includes(n.callee.name) && !p.scope.getBinding(n.callee.name)
                        || !!shared && shared.analyzer.carriesHtml(shared.path);
                }
                const method = propName(n.callee);
                if (method === 'sanitize') return true;
                if (method === 'map' || method === 'flatMap' || method === 'from')
                    return any(p.get('arguments').map(a => isFunction(a.node) ? a : this.functionOf(a)).filter(Boolean));
                return PASS_THROUGH_METHODS.has(method)
                    && any([callee.get('object'), ...p.get('arguments').filter(a => !isFunction(a.node))]);
            }
            default: return false;
        }
    }

    /** 走完整份程式，列出沒轉義的位置。 */
    violations() {
        const found = new Map();
        const add = (p, why) => {
            if (!found.has(p.node.start)) found.set(p.node.start, { path: p, why });
        };
        const check = (p, why) => {
            const parts = this.unsafe(p);
            // 整段都是純文字就整段包，不要拆成好幾個 escHtml
            if (parts.length && parts.every(x => this.inside(x, p)) && !this.carriesHtml(p)) add(p, why);
            else parts.forEach(x => add(x, why));
        };
        const top = p => { while (p.parentPath.isBinaryExpression({ operator: '+' })) p = p.parentPath; return p; };

        let gantt = false;
        traverse(this.ast, { Identifier(p) { if (p.node.name === 'TimelinesChart') { gantt = true; p.stop(); } } });

        traverse(this.ast, {
            TemplateLiteral: p => {
                if (!isMarkup(p)) return;
                p.get('expressions').forEach((e, i) => {
                    check(e, '放進 HTML 前沒有轉義');
                    const before = p.node.quasis[i].value.raw;
                    if (/\s[\w-]+=$/.test(before)) add(e, '屬性值要加引號，否則轉義也擋不住');
                    else if (/\s(?:href|src|action|formaction)=["']$/i.test(before) && this.unsafe(e).length)
                        add(e, '網址開頭不可由資料決定（javascript:）');
                });
            },
            StringLiteral: p => {
                if (!TAG.test(p.node.value) || !p.parentPath.isBinaryExpression({ operator: '+' })) return;
                operands(top(p)).forEach(x => check(x, '放進 HTML 前沒有轉義'));
            },
            AssignmentExpression: p => {
                const left = p.get('left');
                if (!left.isMemberExpression() || !['innerHTML', 'outerHTML'].includes(propName(left.node))) return;
                const right = p.get('right');
                if (!this.serverHtml(right)) check(right, '寫進 innerHTML 前沒有轉義');
            },
            CallExpression: p => {
                const callee = p.get('callee');
                if (!callee.isMemberExpression()) return;
                const method = propName(callee.node);
                if (method === 'insertAdjacentHTML') check(p.get('arguments')[1], '寫進 HTML 前沒有轉義');
                if (method === 'write' && callee.get('object').isIdentifier({ name: 'document' }))
                    p.get('arguments').forEach(a => check(a, '寫進 HTML 前沒有轉義'));
                if (method === 'html' && p.node.arguments.length) check(p.get('arguments')[0], '寫進 HTML 前沒有轉義');
                // timelines-chart 的列名提示框直接 innerHTML = 名稱，掃我們的程式看不到，所以管住入口
                if (gantt && method === 'data' && p.node.arguments[0]?.callee?.name !== 'ganttNames')
                    add(p.get('arguments')[0], '圖表套件會把列名當 HTML 顯示，要先過 ganttNames(…)');
            },
        });
        return [...found.values()].sort((a, b) => a.path.node.start - b.path.node.start);
    }

    inside(x, p) { return x.node.start >= p.node.start && x.node.end <= p.node.end; }

    /**
     * 伺服器回傳的整頁片段：`.then(r => r.text()).then(html => …)` 或 `(await r.text()).trim()`（只刪字也算）。
     * 內容由 Razor 產生、已編碼過。只在「整段放進容器」時算數，拿去拼字串仍要轉義。
     */
    serverHtml(p) {
        if (p.isAwaitExpression()) return this.serverHtml(p.get('argument'));
        if (p.isCallExpression()) {
            const method = propName(p.node.callee);
            const trims = method === 'trim' || (method === 'replace' && p.node.arguments[1]?.value === '');
            return method === 'text' || (trims && this.serverHtml(p.get('callee').get('object')));
        }
        if (!p.isIdentifier()) return false;
        const binding = p.scope.getBinding(p.node.name);
        if (!binding || binding.constantViolations.length) return false;
        if (binding.path.isVariableDeclarator()) return !!binding.path.node.init && this.serverHtml(binding.path.get('init'));
        if (binding.kind !== 'param') return false;
        const then = binding.scope.path.parentPath;
        if (!then.isCallExpression() || propName(then.node.callee) !== 'then') return false;
        const previous = then.get('callee').get('object');   // 前一節：.then(r => r.text())
        const resolver = previous.isCallExpression() && propName(previous.node.callee) === 'then'
            ? previous.get('arguments')[0] : null;
        if (!resolver || !isFunction(resolver.node)) return false;
        const values = this.returnPaths(resolver);
        return values.length > 0 && values.every(v => this.serverHtml(v));
    }
}

// ── 掃描整個 repo ────────────────────────────────────────────────────────────

function filesUnder(dir, extension) {
    const root = path.join(REPO, dir);
    if (!fs.existsSync(root)) return [];
    return fs.readdirSync(root, { withFileTypes: true }).flatMap(entry => {
        const rel = path.join(dir, entry.name);
        if (entry.isDirectory()) return ['libs', 'lib', '__tests__', 'node_modules', 'docs'].includes(entry.name) ? [] : filesUnder(rel, extension);
        return entry.name.endsWith(extension) ? [rel] : [];
    });
}

/** 剝掉外層括號與序列化：Html.Raw(Json.Serialize(x))、System.Text.Json.JsonSerializer.Serialize(x) → x。 */
function unwrap(expression) {
    let e = expression.trim();
    for (;;) {
        const m = /^(?:(?:System\.Text\.Json\.)?JsonSerializer\.Serialize|Json\.Serialize|Html\.Raw)?\(/.exec(e);
        if (!m || skipBalanced(e, m[0].length - 1) !== e.length) return e;
        e = e.slice(m[0].length, -1).trim();
    }
}
/** 資源字串：鍵與參數都是常數的 Localizer["…"]。 */
const RESOURCE = /^\w+\[\s*"[^"]*"(?:\s*,\s*"[^"]*")*\s*\](?:\.Value)?$/;
/** 其他不含使用者資料的寫法：路由產生的網址（參數會百分號編碼）、小數位數與步進、筆數、列舉轉數字。 */
const NOT_DATA = /^(?:Url\.(?:Action|Content)\(.*\)|\w*[sS]tep|baseDp|currentYear|\(int\)[\w.]+|[\w.?]+\.Count(?:\(\))?(?:\s*\?\?\s*\d+)?)$/s;
const isResourceExpression = e => RESOURCE.test(unwrap(e)) || NOT_DATA.test(unwrap(e));

const SHARED = { desktop: 'wwwroot/js', mobile: 'wwwroot/mobile/js' };

function parseUnits(rel, text) {
    const sources = rel.endsWith('.cshtml') ? scriptsOf(text) : [text];
    return sources.map(source => {
        const { js, razor } = rel.endsWith('.cshtml') ? razorToJs(source) : { js: source, razor: new Map() };
        const shared = Object.values(SHARED).includes(path.dirname(rel).split(path.sep).join('/'));
        return { rel, source, razor, shared, ast: parse(js, { sourceType: 'script', allowReturnOutsideFunction: true }) };
    });
}

/** 收集共用腳本提供的全域函式（function 宣告與 window.X = function）。 */
function collectGlobals(units, globals) {
    for (const unit of units) {
        const analyzer = new Analyzer(unit, globals);
        traverse(unit.ast, {
            Program(p) {
                p.get('body').forEach(s => { if (s.isFunctionDeclaration()) globals.set(s.node.id.name, { path: s, analyzer }); });
            },
            AssignmentExpression(p) {
                const left = p.node.left;
                if (left.type !== 'MemberExpression' || left.object.name !== 'window') return;
                const right = p.get('right');
                const name = propName(left);
                if (name && isFunction(right.node) && !globals.has(name)) globals.set(name, { path: right, analyzer });
            },
        });
    }
}

function scanUnits(units, globals) {
    return units.flatMap(unit => new Analyzer(unit, globals).violations()
        .map(({ path: p, why }) => ({
            file: unit.rel.split(path.sep).join('/'),
            line: p.node.loc.start.line,
            start: p.node.start,
            end: p.node.end,
            code: unit.source.slice(p.node.start, p.node.end),
            why,
        })));
}

/** 掃單一段程式（測試用）。globals：額外的共用腳本原始碼。 */
function scanSource(text, { rel = 'sample.js', shared = [] } = {}) {
    const globals = new Map();
    collectGlobals(shared.flatMap((s, i) => parseUnits(`${SHARED.desktop}/shared${i}.js`, s)), globals);
    return scanUnits(parseUnits(rel, text), globals);
}

/** 掃整個專案；unparsed 是剖析不了的檔案（等於沒檢查，不可當作沒有違規）。 */
function scanRepo() {
    const unparsed = [];
    const load = files => files.flatMap(rel => {
        try { return parseUnits(rel, fs.readFileSync(path.join(REPO, rel), 'utf-8').replace(/^\uFEFF/, ' ')); }
        catch (e) { unparsed.push(`${rel}: ${e.message}`); return []; }
    });
    const views = load(['Modules', 'Views', 'Pages', 'Areas'].flatMap(d => filesUnder(d, '.cshtml')));
    const desktop = load(filesUnder(SHARED.desktop, '.js'));
    const mobile = load(filesUnder('wwwroot/mobile', '.js'));

    const desktopGlobals = new Map();
    collectGlobals(desktop, desktopGlobals);
    const mobileGlobals = new Map();
    collectGlobals(desktop.filter(u => u.rel.endsWith('html-escape.js')), mobileGlobals);
    collectGlobals(mobile.filter(u => path.dirname(u.rel) === path.normalize(SHARED.mobile)), mobileGlobals);

    return {
        violations: [...scanUnits(views, desktopGlobals), ...scanUnits(desktop, desktopGlobals), ...scanUnits(mobile, mobileGlobals)],
        unparsed,
        counts: { views: views.length, desktop: desktop.length, mobile: mobile.length },
    };
}

module.exports = { REPO, scanRepo, scanSource, razorToJs, scriptsOf };
