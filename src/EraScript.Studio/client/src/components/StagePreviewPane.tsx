import { Alert, Avatar, Button, Chip, Tabs } from '@heroui/react';
import { ChevronLeft, ChevronRight, Lock, Music, RotateCcw, Sparkles } from 'lucide-react';
import type { ErkStageSnapshot, VisualDiagnosticDto } from '../types';

interface StagePreviewPaneProps {
  fileKind?: string;
  snapshot?: ErkStageSnapshot | null;
  diagnostics: VisualDiagnosticDto[];
  compiledLua: string;
  inspectorTab: string;
  onInspectorTabChange: (tab: string) => void;
  onStep: (delta: number) => void;
  onSelectBlock: (blockId: string) => void;
}

function renderFormattedDialogue(text: string) {
  const tokens = text.split(/(\{[a-zA-Z0-9_]+\}|\[[^\]]+\])/g);
  return tokens.map((tok, i) => {
    if (/^\{[a-zA-Z0-9_]+\}$/.test(tok)) {
      return (
        <span key={i} className="font-mono-code text-amber-300 font-semibold">
          {tok}
        </span>
      );
    }
    if (/^\[[^\]]+\]$/.test(tok)) {
      return (
        <span key={i} className="font-mono-code text-pink-400 text-xs mx-0.5">
          {tok}
        </span>
      );
    }
    return <span key={i}>{tok}</span>;
  });
}

export function StagePreviewPane({
  fileKind,
  snapshot,
  diagnostics,
  compiledLua,
  inspectorTab,
  onInspectorTabChange,
  onStep,
  onSelectBlock,
}: StagePreviewPaneProps) {
  const bg = snapshot?.background || 'default_stage';
  const bgClass = bg.includes('cafe') || bg.includes('counter') ? 'stage-bg-cafe' : 'stage-bg-night';

  return (
    <div className="flex flex-col h-full min-h-0">
      {/* 舞台标题与步进控制 */}
      <div className="flex items-center justify-between px-3.5 py-2.5 border-b border-border bg-surface">
        <span className="text-[11px] font-bold uppercase tracking-wider text-muted">
          实时舞台预览 (WebGAL Stage)
        </span>
        <div className="flex items-center gap-1">
          <Button size="sm" variant="ghost" isIconOnly aria-label="上一帧" onPress={() => onStep(-1)}>
            <ChevronLeft className="size-4" />
          </Button>
          <Button size="sm" variant="ghost" isIconOnly aria-label="下一帧" onPress={() => onStep(1)}>
            <ChevronRight className="size-4" />
          </Button>
          <Button size="sm" variant="ghost" isIconOnly aria-label="回到开头" onPress={() => onStep(0)}>
            <RotateCcw className="size-3.5" />
          </Button>
        </div>
      </div>

      {/* 16:9 WebGAL 风格舞台视口 */}
      <div className="p-3 border-b border-border bg-surface/60 shrink-0">
        <div
          className={`relative h-[268px] rounded-xl border border-border overflow-hidden flex flex-col justify-between ${bgClass}`}
        >
          {/* HUD 信息栏 */}
          <div className="flex flex-wrap items-center gap-1.5 p-2.5 z-10">
            {snapshot ? (
              <>
                <Chip size="sm" variant="soft" color="default" className="bg-black/60 text-slate-200 font-mono-code text-[10px]">
                  BG: {bg}
                </Chip>
                {snapshot.bgm && (
                  <Chip size="sm" variant="soft" color="accent" className="bg-black/60 font-mono-code text-[10px]">
                    <Music className="size-3 mr-1" />
                    {snapshot.bgm}
                  </Chip>
                )}
                <Chip size="sm" variant="soft" color="default" className="bg-black/60 text-slate-300 font-mono-code text-[10px]">
                  {snapshot.cameraZoom}x · L{snapshot.line}
                </Chip>
              </>
            ) : (
              <Chip size="sm" variant="soft" color="default" className="bg-black/50 text-slate-300 text-[10px]">
                {fileKind === 'Config' ? '角色/数据表单模式' : '选择 .erk 文件实时预览'}
              </Chip>
            )}
          </div>

          {/* 舞台立绘区 */}
          <div className="flex items-end justify-center gap-4 px-4 flex-1">
            {(snapshot?.charactersOnStage || []).map((ch) => (
              <div
                key={ch.key}
                className={`flex flex-col items-center px-3 py-2 rounded-xl border transition-all ${
                  ch.isSpeaking
                    ? 'bg-indigo-950/80 border-accent scale-105 shadow-lg opacity-100'
                    : 'bg-black/45 border-white/10 scale-95 opacity-60'
                }`}
              >
                <Avatar size="md" color={ch.isSpeaking ? 'accent' : 'default'}>
                  <Avatar.Fallback>{(ch.displayName || ch.key).slice(0, 1)}</Avatar.Fallback>
                </Avatar>
                <span className="text-xs font-bold text-white mt-1">{ch.displayName || ch.key}</span>
                <span className="font-mono-code text-[10px] text-amber-300">({ch.expression})</span>
              </div>
            ))}
          </div>

          {/* 交互式分支选项浮层 */}
          {snapshot && snapshot.activeChoices.length > 0 && (
            <div className="absolute inset-x-5 top-11 bottom-[86px] flex flex-col justify-center gap-1.5 z-20">
              {snapshot.activeChoices.map((c) => (
                <Button
                  key={c.choiceId + c.label}
                  size="sm"
                  variant="secondary"
                  fullWidth
                  className="justify-between bg-slate-950/90 border border-accent/60 hover:bg-accent/35 text-white backdrop-blur-md"
                  onPress={() => {
                    if (c.firstBlockId) onSelectBlock(c.firstBlockId);
                  }}
                >
                  <span className="truncate">▸ {c.label}</span>
                  {c.lockExpr && (
                    <span className="flex items-center gap-1 text-[10px] text-amber-300 font-mono-code shrink-0">
                      <Lock className="size-3" />
                      {c.reason || c.lockExpr}
                    </span>
                  )}
                </Button>
              ))}
            </div>
          )}

          {/* 底部 WebGAL 玻璃拟态对话框 */}
          <div className="bg-slate-950/88 border-t border-white/15 backdrop-blur-md px-3.5 py-2.5 min-h-[78px] z-10">
            <div className="text-xs font-bold text-sky-300 min-h-[16px] mb-1">
              {snapshot && !snapshot.isNarration && snapshot.speakerName
                ? `${snapshot.speakerName}${snapshot.expression ? ` (${snapshot.expression})` : ''}`
                : ''}
            </div>
            <div
              className={`text-[13px] leading-relaxed ${
                snapshot?.isNarration ? 'italic text-slate-300' : 'text-slate-100'
              }`}
            >
              {snapshot?.text ? (
                renderFormattedDialogue(snapshot.text)
              ) : (
                <span className="text-muted text-xs">
                  {snapshot
                    ? '(当前帧为演出动作或段落入口，点击 ▶ 步进下一帧)'
                    : '点击左侧或中间任意 .erk 积木块，即时渲染视觉小说舞台。'}
                </span>
              )}
            </div>
          </div>
        </div>
      </div>

      {/* 下方诊断 / Lua / 动作轨 Tabs */}
      <Tabs
        selectedKey={inspectorTab}
        onSelectionChange={(k) => onInspectorTabChange(String(k))}
        className="flex flex-col flex-1 min-h-0"
      >
        <Tabs.ListContainer className="px-2 pt-2 border-b border-border bg-surface">
          <Tabs.List aria-label="检查器面板" className="w-full">
            <Tabs.Tab id="diagnostics" className="flex-1 text-xs">
              实时诊断 ({diagnostics.length})
              <Tabs.Indicator />
            </Tabs.Tab>
            <Tabs.Tab id="lua" className="flex-1 text-xs">
              Lua 5.4
              <Tabs.Indicator />
            </Tabs.Tab>
            <Tabs.Tab id="actions" className="flex-1 text-xs">
              动作轨 ({snapshot?.actionLog.length ?? 0})
              <Tabs.Indicator />
            </Tabs.Tab>
          </Tabs.List>
        </Tabs.ListContainer>

        <Tabs.Panel id="diagnostics" className="flex-1 overflow-y-auto p-3">
          {diagnostics.length === 0 ? (
            <Alert status="success">
              <Alert.Indicator />
              <Alert.Content>
                <Alert.Title>校验通过</Alert.Title>
                <Alert.Description>语法、表情、素質白名单与本地化标签全部 0 问题。</Alert.Description>
              </Alert.Content>
            </Alert>
          ) : (
            <div className="flex flex-col gap-2">
              {diagnostics.map((d, i) => (
                <Alert
                  key={`${d.code}_${d.line}_${i}`}
                  status={d.severity === 'Error' ? 'danger' : d.severity === 'Warning' ? 'warning' : 'accent'}
                >
                  <Alert.Indicator />
                  <Alert.Content>
                    <Alert.Title className="font-mono-code text-xs">
                      {d.code} · 第 {d.line} 行
                    </Alert.Title>
                    <Alert.Description className="text-xs">{d.message}</Alert.Description>
                  </Alert.Content>
                </Alert>
              ))}
            </div>
          )}
        </Tabs.Panel>

        <Tabs.Panel id="lua" className="flex-1 overflow-y-auto p-3">
          <pre className="font-mono-code text-[11px] leading-relaxed whitespace-pre-wrap text-indigo-200 m-0">
            {compiledLua || '// 编译存在错误，暂无 Lua 输出'}
          </pre>
        </Tabs.Panel>

        <Tabs.Panel id="actions" className="flex-1 overflow-y-auto p-3">
          {!snapshot || snapshot.actionLog.length === 0 ? (
            <div className="text-xs text-muted p-2">当前帧之前暂无 DO 演出动作。</div>
          ) : (
            <div className="flex flex-col gap-1.5">
              {snapshot.actionLog.map((act, i) => (
                <div
                  key={i}
                  className="flex items-center gap-2 rounded-lg bg-surface-secondary px-2.5 py-1.5 font-mono-code text-[11px] text-amber-300"
                >
                  <Sparkles className="size-3 shrink-0" />
                  <span className="truncate">DO {act}</span>
                </div>
              ))}
            </div>
          )}
        </Tabs.Panel>
      </Tabs>
    </div>
  );
}
