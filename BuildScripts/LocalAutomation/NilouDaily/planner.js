(function () {
    function countsFrom(result, materials) {
        if (!materials.some(item => result[item.name] !== undefined)) {
            throw new Error("整组目标物品均未识别，无法确认当前库存页面。");
        }
        return materials.map(item => {
            const count = result[item.name];
            if (count === undefined) return 0;
            if (!Number.isInteger(count) || count < 0) {
                throw new Error("库存未能确认：" + item.name + "，结果=" + count);
            }
            return count;
        });
    }
    function units(counts) {
        return counts.reduce((total, count, index) => total + count * Math.pow(3, index), 0);
    }
    function rewardCounts(rewards, materials) {
        const counts = materials.map(item => rewards[item.name] ?? 0);
        if (counts.some(count => !Number.isInteger(count) || count < 0) || units(counts) <= 0) return null;
        return counts;
    }
    return { countsFrom, units, rewardCounts };
})();
