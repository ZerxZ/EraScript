namespace EraScript.Runtime.Abstractions;

/// <summary>
/// 零 Lua 标准库依赖的纯 Lua 5.1+ 通用运行时原语引导脚本。
/// 仅依赖基础表语法、闭包与安全的 <c>setmetatable</c>/<c>getmetatable</c>/<c>next</c>，
/// 不调用任何 Lua <c>string</c>/<c>table</c>/<c>math</c>/<c>os</c>/<c>io</c>/<c>debug</c> 内置库，
/// 从而可在 LuaCSharp / NLua (Lua 5.4) / MoonSharp / LuaJIT / Luau 等任意 VM 上零重复复用。
/// </summary>
public static class EraRuntimeBootstrap
{
    /// <summary>
    /// 由 <see cref="PureLuaIntrinsicsChunk"/> 统一定义的纯 Lua 语言原语清单（单点真源）。
    /// 所有后端（<c>EraRuntime</c> / <c>LuaCSharpBackend</c> / <c>NLuaBackend</c> / <c>MoonSharpBackend</c>）全部共享此清单。
    /// </summary>
    public static IReadOnlyList<string> PureLuaIntrinsicNames { get; } =
    [
        "__era_erk_define",
        "__era_erk_set",
        "__era_opt",
        "__era_opt_call",
        "__era_coalesce",
        "__era_with",
        "__era_spread_array",
        "__era_spread_obj",
        "__era_slice",
        "__era_index_end",
        "__era_in",
        "__era_iter",
        "__era_push",
        "__era_filter",
        "__era_map",
        "__era_find",
        "__era_some",
        "__era_every",
        "__era_count",
        "__era_sort_by",
        "__era_take",
    ];

    /// <summary>
    /// 需由各宿主运行时（<c>EraRuntime</c> / <c>EraEngine</c>）直接绑定的 C# 桥接原语清单。
    /// </summary>
    public static IReadOnlyList<string> HostBridgeIntrinsicNames { get; } =
    [
        "__era_tick",
        "__era_panic",
        "__era_str",
        "__era_str_contains",
        "__era_len",
        "__era_say",
        "__era_register_hook",
        "__era_register_config",
        "__era_import",
        "__era_include",
    ];

    /// <summary>
    /// 全部运行期 <c>__era_*</c> 原语总清单（纯 Lua 原语 + C# 宿主桥接原语）。
    /// </summary>
    public static IReadOnlyList<string> AllIntrinsicNames { get; } =
        [.. PureLuaIntrinsicNames, .. HostBridgeIntrinsicNames];

    public const string PureLuaIntrinsicsChunk = """
        -- One state table per VM. Re-loading a chapter must retain false and zero.
        function __era_erk_set(key, value)
          if type(value) ~= type(__era_erk_defaults[key]) or
             (type(value) == "number" and value - value ~= 0) then
            __era_panic("Incompatible @STATE value: " .. key)
            return
          end
          __era_erk_state[key] = value
        end

        function __era_erk_define(key, initial)
          __era_erk_defaults = __era_erk_defaults or {}
          __era_erk_state = __era_erk_state or {}
          local previous = __era_erk_defaults[key]
          if previous ~= nil and previous ~= initial then
            __era_panic("Conflicting @STATE default: " .. key)
            return
          end
          local value = __era_erk_state[key]
          if value ~= nil and type(value) ~= type(initial) then
            __era_panic("Incompatible @STATE value: " .. key)
            return
          end
          __era_erk_defaults[key] = initial
          if value == nil then __era_erk_state[key] = initial end
        end

        function __era_opt(obj, key)
          if obj == nil then return nil end
          return obj[key]
        end

        function __era_opt_call(fn, ...)
          if fn == nil then return nil end
          return fn(...)
        end

        function __era_coalesce(a, b)
          if a == nil then return b end
          return a
        end

        function __era_with(src, overrides)
          local copy = {}
          if getmetatable ~= nil then
            local mt = getmetatable(src)
            if mt ~= nil then setmetatable(copy, mt) end
          end
          if src ~= nil and next ~= nil then
            local k, v = next(src, nil)
            while k ~= nil do
              copy[k] = v
              k, v = next(src, k)
            end
          end
          if overrides ~= nil and next ~= nil then
            local k, v = next(overrides, nil)
            while k ~= nil do
              copy[k] = v
              k, v = next(overrides, k)
            end
          end
          return copy
        end

        function __era_spread_array(parts)
          local out = {}
          local idx = 1
          for i = 1, #parts do
            local p = parts[i]
            if p.__spread then
              local sub = p.value
              if sub ~= nil then
                for j = 1, #sub do
                  out[idx] = sub[j]
                  idx = idx + 1
                end
              end
            else
              out[idx] = p.value
              idx = idx + 1
            end
          end
          return out
        end

        function __era_spread_obj(items)
          local out = {}
          for i = 1, #items do
            local item = items[i]
            if item.__spread then
              local sub = item.value
              if sub ~= nil and next ~= nil then
                local k, v = next(sub, nil)
                while k ~= nil do
                  out[k] = v
                  k, v = next(sub, k)
                end
              end
            else
              if item.key ~= nil then
                out[item.key] = item.value
              end
            end
          end
          return out
        end

        function __era_slice(arr, startZero, endExcl)
          if arr == nil then return {} end
          local len = #arr
          local s = startZero or 0
          local e = endExcl
          if e == nil then e = len end
          if s < 0 then s = 0 end
          if s > len then s = len end
          if e < s then e = s end
          if e > len then e = len end
          local out = {}
          local outIdx = 1
          for i = s, e - 1 do
            out[outIdx] = arr[i + 1]
            outIdx = outIdx + 1
          end
          return out
        end

        function __era_index_end(arr, fromEnd)
          if arr == nil then return nil end
          local idx = #arr - fromEnd + 1
          if idx < 1 or idx > #arr then return nil end
          return arr[idx]
        end

        function __era_in(item, collection)
          if collection == nil then return false end
          if type(collection) == "string" then
            if type(item) ~= "string" then return false end
            return __era_str_contains(collection, item)
          end
          for i = 1, #collection do
            if collection[i] == item then return true end
          end
          if item ~= nil and collection[item] ~= nil then return true end
          return false
        end

        local function __era_table_iter(tbl, i)
          local n = i + 1
          local v = tbl[n]
          if v == nil then return nil end
          return n, v
        end

        local function __era_empty_iter()
          return nil
        end

        function __era_iter(collection)
          if collection == nil then return __era_empty_iter, nil, 0 end
          return __era_table_iter, collection, 0
        end

        function __era_push(arr, item)
          local n = #arr + 1
          arr[n] = item
          return n
        end

        function __era_filter(arr, fn)
          local out = {}
          local idx = 1
          for i = 1, #arr do
            local item = arr[i]
            if fn(item, i - 1) then
              out[idx] = item
              idx = idx + 1
            end
          end
          return out
        end

        function __era_map(arr, fn)
          local out = {}
          for i = 1, #arr do
            out[i] = fn(arr[i], i - 1)
          end
          return out
        end

        function __era_find(arr, fn)
          for i = 1, #arr do
            local item = arr[i]
            if fn(item, i - 1) then return item end
          end
          return nil
        end

        function __era_some(arr, fn)
          for i = 1, #arr do
            if fn(arr[i], i - 1) then return true end
          end
          return false
        end

        function __era_every(arr, fn)
          for i = 1, #arr do
            if not fn(arr[i], i - 1) then return false end
          end
          return true
        end

        function __era_count(arr, fn)
          if fn == nil then return #arr end
          local c = 0
          for i = 1, #arr do
            if fn(arr[i], i - 1) then c = c + 1 end
          end
          return c
        end

        local function __era_key_gt(a, b)
          local ta = type(a)
          local tb = type(b)
          if ta == tb and (ta == "number" or ta == "string") then
            return a > b
          end
          return __era_str(a) > __era_str(b)
        end

        function __era_sort_by(arr, keyFn)
          local n = #arr
          local copy = {}
          local keys = {}
          for i = 1, n do
            copy[i] = arr[i]
            keys[i] = keyFn(arr[i])
          end
          -- 稳定插入排序（零 Lua table.sort 依赖，保证相等键保持原序）
          for i = 2, n do
            local v = copy[i]
            local k = keys[i]
            local j = i - 1
            while j >= 1 and __era_key_gt(keys[j], k) do
              copy[j + 1] = copy[j]
              keys[j + 1] = keys[j]
              j = j - 1
            end
            copy[j + 1] = v
            keys[j + 1] = k
          end
          return copy
        end

        function __era_take(arr, n)
          if arr == nil or n == nil or n <= 0 then return {} end
          local out = {}
          local limit = #arr
          if n < limit then limit = n end
          for i = 1, limit do
            out[i] = arr[i]
          end
          return out
        end

        -- 内置零标准库 StringBuilder（分治归并 O(N log N) 拼接 + 缓存 + 缩进辅助，跨所有 Lua VM 后端一致可用）
        StringBuilder = {}
        StringBuilder.__index = StringBuilder

        local function __sb_join_parts(parts, count)
          if count <= 0 then return "" end
          if count == 1 then return parts[1] end
          local cur = {}
          for i = 1, count do cur[i] = parts[i] end
          local n = count
          while n > 1 do
            local nxt = {}
            local m = 0
            local i = 1
            while i <= n do
              m = m + 1
              if i + 1 <= n then
                nxt[m] = cur[i] .. cur[i + 1]
              else
                nxt[m] = cur[i]
              end
              i = i + 2
            end
            cur = nxt
            n = m
          end
          return cur[1]
        end

        function StringBuilder.new(initial)
          local self = setmetatable({
            __type = "StringBuilder",
            _parts = {},
            _n = 0,
            length = 0,
            is_empty = true,
            indent_level = 0,
          }, StringBuilder)
          if initial ~= nil then
            self:append(initial)
          end
          return self
        end

        function StringBuilder:append(val)
          if val == nil then return self end
          local s = __era_str(val)
          if s == "" then return self end
          local n = self._n + 1
          self._parts[n] = s
          self._n = n
          self.length = self.length + __era_len(s)
          self.is_empty = self.length == 0
          return self
        end

        function StringBuilder:append_line(val)
          if val ~= nil then
            self:append(val)
          end
          return self:append("\n")
        end

        function StringBuilder:append_join(sep, items)
          if items == nil then return self end
          local sepStr = sep ~= nil and __era_str(sep) or ""
          for i = 1, #items do
            if i > 1 and sepStr ~= "" then
              self:append(sepStr)
            end
            self:append(items[i])
          end
          return self
        end

        function StringBuilder:append_lines(items)
          if items == nil then return self end
          for i = 1, #items do
            self:append_line(items[i])
          end
          return self
        end

        function StringBuilder:indent(delta)
          local d = delta
          if d == nil then d = 1 end
          self.indent_level = self.indent_level + d
          if self.indent_level < 0 then self.indent_level = 0 end
          return self
        end

        function StringBuilder:dedent(delta)
          local d = delta
          if d == nil then d = 1 end
          return self:indent(-d)
        end

        function StringBuilder:append_indent(val)
          for i = 1, self.indent_level do
            self:append("    ")
          end
          if val ~= nil then
            self:append(val)
          end
          return self
        end

        function StringBuilder:append_indent_line(val)
          self:append_indent(val)
          return self:append("\n")
        end

        function StringBuilder:clear()
          self._parts = {}
          self._n = 0
          self.length = 0
          self.is_empty = true
          self.indent_level = 0
          return self
        end

        function StringBuilder:to_string()
          if self._n == 0 then return "" end
          if self._n == 1 then return self._parts[1] end
          local joined = __sb_join_parts(self._parts, self._n)
          self._parts = { joined }
          self._n = 1
          return joined
        end

        -- 一等 Result<T, E> 原型与 Ok(v) / Err(e) 构造器（零 Lua 标准库依赖）
        local __EraResult = {}
        __EraResult.__index = __EraResult

        function __EraResult:unwrap()
          if self.is_ok then return self.value end
          __era_panic("Result.unwrap() called on Err: " .. __era_str(self.error))
        end

        function __EraResult:unwrap_or(fallback)
          if self.is_ok then return self.value end
          return fallback
        end

        function __EraResult:map(fn)
          if not self.is_ok then return self end
          return Ok(fn(self.value))
        end

        function __EraResult:map_err(fn)
          if self.is_ok then return self end
          return Err(fn(self.error))
        end

        function __EraResult:and_then(fn)
          if not self.is_ok then return self end
          return fn(self.value)
        end

        function Ok(value)
          return setmetatable({ __type = "Result", is_ok = true, is_err = false, value = value, error = nil }, __EraResult)
        end

        function Err(err)
          return setmetatable({ __type = "Result", is_ok = false, is_err = true, value = nil, error = err }, __EraResult)
        end
        """;
}
