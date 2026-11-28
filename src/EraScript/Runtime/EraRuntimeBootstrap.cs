namespace EraScript.Runtime.Abstractions;

/// <summary>
/// 零 Lua 标准库依赖的纯 Lua 5.1+ 通用运行时原语引导脚本。
/// 仅依赖基础表语法、闭包与安全的 <c>setmetatable</c>/<c>getmetatable</c>/<c>next</c>，
/// 不调用任何 Lua <c>string</c>/<c>table</c>/<c>math</c>/<c>os</c>/<c>io</c>/<c>debug</c> 内置库，
/// 从而可在 LuaCSharp / NLua (Lua 5.4) / MoonSharp / LuaJIT / Luau 等任意 VM 上零重复复用。
/// </summary>
public static class EraRuntimeBootstrap
{
    public const string PureLuaIntrinsicsChunk = """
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
            while j >= 1 and keys[j] > k do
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
          local out = {}
          local limit = #arr
          if n < limit then limit = n end
          for i = 1, limit do
            out[i] = arr[i]
          end
          return out
        end
        """;
}
