// The last discount code a customer enters is the one that counts.
exports.discount = (codes) => codes.findLast((code) => code.active);

exports.total = (items) => items.reduce((sum, item) => sum + item.price * item.count, 0);
