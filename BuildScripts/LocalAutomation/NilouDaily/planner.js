(function () {
    function countsFrom(result, materials) {
        return materials.map(item => {
            const count = result[item.name];
            if (!Number.isInteger(count) || count < 0) {
                throw new Error("库存未能确认：" + item.name + "，结果=" + count);
            }
            return count;
        });
    }
    function enough(counts, materials) {
        let carry = 0;
        for (let index = 0; index < materials.length; index++) {
            const available = counts[index] + carry;
            if (available < materials[index].required) return false;
            carry = Math.floor((available - materials[index].required) / 3);
        }
        return true;
    }
    function units(counts) {
        return counts.reduce((total, count, index) => total + count * Math.pow(3, index), 0);
    }
    return { countsFrom, enough, units };
})();
