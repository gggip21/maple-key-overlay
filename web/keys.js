// 공용: 메이플 단축키 UI(스크린샷)의 키 배치. 단위(u) = 키 간격 33px (UI 100% 기준), 키 크기 = 간격 - 1px.
// 좌표는 Esc 키 좌상단을 (0,0)으로 한 값이다. 실제 스크린샷에서 측정했다.
(function (global) {
  var PX = 33;                       // 기준 간격(px)
  var ROW_Y = [0, 38, 71, 104, 137, 170].map(function (v) { return v / PX; }); // F행만 아래 행과 약간 더 떨어져 있음
  var NAV = 504 / PX;                // 오른쪽 네비게이션 블록 시작 (15.27u)

  var L = [];
  var NP = 611 / PX;                 // 넘버패드 블록 시작 (18.52u)
  function k(id, label, x, row, w, h, grp) { L.push({ id: id, label: label || id, x: x, y: ROW_Y[row], w: w || 1, h: h || 1, row: row, grp: grp || '' }); }

  // 0행: Esc / F1~F12 / PrtSc ScrLk Pause
  k('Esc', 'Esc', 0, 0);
  [2, 3, 4, 5].forEach(function (x, i) { k('F' + (i + 1), 'F' + (i + 1), x, 0); });
  [215, 248, 281, 314].forEach(function (px, i) { k('F' + (i + 5), 'F' + (i + 5), px / PX, 0); });
  [11, 12, 13, 14].forEach(function (x, i) { k('F' + (i + 9), 'F' + (i + 9), x, 0); });
  k('PrtSc', 'Psc', NAV, 0); k('ScrLk', 'Slk', NAV + 1, 0); k('Pause', 'Brk', NAV + 2, 0);

  // 1행: ` 1..0 - = Backspace / Ins Home PgUp
  k('`', '`', 0, 1);
  '1234567890'.split('').forEach(function (c, i) { k(c, c, i + 1, 1); });
  k('-', '-', 11, 1); k('=', '=', 12, 1); k('Backspace', 'Bksp', 13, 1, 2);
  k('Ins', 'Ins', NAV, 1); k('Home', 'Hm', NAV + 1, 1); k('PgUp', 'PgUp', NAV + 2, 1);

  // 2행: Tab QWERTYUIOP [ ] \ / Del End PgDn
  k('Tab', 'Tab', 0, 2, 1.5);
  'QWERTYUIOP'.split('').forEach(function (c, i) { k(c, c, 1.5 + i, 2); });
  k('[', '[', 11.5, 2); k(']', ']', 12.5, 2); k('\\', '\\', 13.5, 2, 1.5);
  k('Del', 'Del', NAV, 2); k('End', 'End', NAV + 1, 2); k('PgDn', 'PgDn', NAV + 2, 2);

  // 3행: Caps ASDFGHJKL ; ' Enter
  k('Caps', 'Caps', 0, 3, 2);
  'ASDFGHJKL'.split('').forEach(function (c, i) { k(c, c, 2 + i, 3); });
  k(';', ';', 11, 3); k("'", "'", 12, 3); k('Enter', 'Enter', 13, 3, 2);

  // 4행: Shift ZXCVBNM , . / Shift / ↑
  var SX = 81 / PX;                  // Z 시작 (2.4545u)
  k('ShiftL', 'Shift', 0, 4, SX);
  'ZXCVBNM'.split('').forEach(function (c, i) { k(c, c, SX + i, 4); });
  k(',', ',', SX + 7, 4); k('.', '.', SX + 8, 4); k('/', '/', SX + 9, 4);
  k('ShiftR', 'Shift', SX + 10, 4, 15 - (SX + 10));
  k('Up', '↑', NAV + 1, 4);

  // 5행: Ctrl Win Alt Space Alt Menu Ctrl / ← ↓ →
  k('CtrlL', 'Ctrl', 0, 5, 1.5); k('WinL', 'Win', 1.5, 5, 1.5); k('AltL', 'Alt', 3, 5, 1.5);
  k('Space', 'Space', 4.5, 5, 6);
  k('AltR', 'Alt', 10.5, 5, 1.5); k('Menu', '≡', 12, 5, 1.5); k('CtrlR', 'Ctrl', 13.5, 5, 1.5);
  k('Left', '←', NAV, 5); k('Down', '↓', NAV + 1, 5); k('Right', '→', NAV + 2, 5);

  // 넘버패드 블록 (스크린샷의 '넘버패드 이동 모드' 화면과 같은 배치)
  k('NumLock', 'Num', NP, 1, 1, 1, 'np'); k('Num/', '/', NP + 1, 1, 1, 1, 'np'); k('Num*', '*', NP + 2, 1, 1, 1, 'np'); k('Num-', '-', NP + 3, 1, 1, 1, 'np');
  k('Num7', '7', NP, 2, 1, 1, 'np'); k('Num8', '8', NP + 1, 2, 1, 1, 'np'); k('Num9', '9', NP + 2, 2, 1, 1, 'np'); k('Num+', '+', NP + 3, 2, 1, 2, 'np');
  k('Num4', '4', NP, 3, 1, 1, 'np'); k('Num5', '5', NP + 1, 3, 1, 1, 'np'); k('Num6', '6', NP + 2, 3, 1, 1, 'np');
  k('Num1', '1', NP, 4, 1, 1, 'np'); k('Num2', '2', NP + 1, 4, 1, 1, 'np'); k('Num3', '3', NP + 2, 4, 1, 1, 'np'); k('NumEnter', 'Ent', NP + 3, 4, 1, 2, 'np');
  k('Num0', '0', NP, 5, 2, 1, 'np'); k('Num.', '.', NP + 2, 5, 1, 1, 'np');

  global.MKO_NAV = NAV; global.MKO_NP = NP;
  global.MKO_LAYOUT = L;
  global.MKO_PX = PX;
  // 표시용 이름 (오버레이 카드 라벨)
  var names = {};
  L.forEach(function (e) { names[e.id] = e.label; });
  names.CtrlL = 'Ctrl'; names.CtrlR = 'Ctrl'; names.ShiftL = 'Shift'; names.ShiftR = 'Shift'; names.AltL = 'Alt'; names.AltR = 'Alt';
  names.NumLock = 'Num'; names.Num0 = 'Num0'; names['Num.'] = 'Num.'; names.NumEnter = 'Ent';
  ['1', '2', '3', '4', '5', '6', '7', '8', '9'].forEach(function (d) { names['Num' + d] = 'Num' + d; });
  names['Num/'] = 'Num/'; names['Num*'] = 'Num*'; names['Num-'] = 'Num-'; names['Num+'] = 'Num+';
  names.Hangul = '한/영'; names.Hanja = '한자'; names.Caps = 'Caps';
  global.MKO_NAMES = names;
  global.mkoLabel = function (id) { return names[id] || id; };
})(window);
