-- example/content/lua_interop/report_consumer.lua
-- 场景 ⑤：纯原生 Lua 消费端 —— 反向加载并调用 .ers 编译产出的模块（函数、枚举、记录与类）！

local order_service = __era_import("./order_service.ers")

local receipt = order_service.build_receipt("星野", { 120, 90, 90 }, 0.2)
local card = order_service.LoyaltyCard.new("星野", 120)
local total_points = card:add_points(40)
local is_paid = (receipt.status == order_service.OrderStatus.Paid)

return {
    tag = receipt.tag,
    summary = receipt.summary,
    final_price = receipt.final_price,
    is_paid = is_paid,
    points = total_points,
    badge = card:badge(),
}
