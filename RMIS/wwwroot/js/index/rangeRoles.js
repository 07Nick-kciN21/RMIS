/**
 * 依資料庫記錄的起訖點索引決定每個範圍點的角色（後端 RangePointIndex 有相同的合法性規則）：
 * - 索引需落在範圍點數量內，且起點與終點不可為同一點
 * - 兩者皆未記錄（舊資料）時沿用「第一點 = 起點、最後一點 = 終點」
 * @param {number} count - 範圍點數量
 * @param {number|null} startIndex
 * @param {number|null} endIndex
 * @returns {Array<'start'|'end'|'middle'>}
 */
export function resolveRangeRoles(count, startIndex, endIndex) {
    const valid = i => Number.isInteger(i) && i >= 0 && i < count;
    let start, end;
    if (startIndex == null && endIndex == null) {
        start = count >= 1 ? 0 : -1;
        end = count >= 2 ? count - 1 : -1;
    } else {
        start = valid(startIndex) ? startIndex : -1;
        end = valid(endIndex) && endIndex !== start ? endIndex : -1;
    }
    return Array.from({ length: count }, (_, i) => i === start ? 'start' : i === end ? 'end' : 'middle');
}

/**
 * 由 rangePoints 的 role 取得送出用的起訖點索引（找不到時為 -1）
 * @param {Array<{role: string}>} rangePoints
 */
export function getRoleIndexes(rangePoints) {
    return {
        start: rangePoints.findIndex(p => p.role === 'start'),
        end: rangePoints.findIndex(p => p.role === 'end')
    };
}
