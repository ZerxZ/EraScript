import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Avatar,
  Button,
  Chip,
  Separator,
  Spinner,
  Surface,
  Tabs,
  TextArea,
} from '@heroui/react';
import {
  BookOpen,
  Code2,
  Database,
  FileCode,
  FolderOpen,
  GitFork,
  Heart,
  Layers,
  Moon,
  Plus,
  Save,
  Sun,
} from 'lucide-react';
import { studioApi } from './api';
import { ErcFormEditor } from './components/ErcFormEditor';
import { ErkBlockEditor } from './components/ErkBlockEditor';
import { ErkFlowGraph } from './components/ErkFlowGraph';
import { StagePreviewPane } from './components/StagePreviewPane';
import type {
  ErcVisualDocument,
  ErkVisualBlock,
  ErkVisualDocument,
  StudioFilePayload,
  StudioProjectPayload,
} from './types';

export default function App() {
  const [project, setProject] = useState<StudioProjectPayload | null>(null);
  const [fileData, setFileData] = useState<StudioFilePayload | null>(null);
  const [viewMode, setViewMode] = useState<'visual' | 'flow' | 'source'>('visual');
  const [inspectorTab, setInspectorTab] = useState('diagnostics');
  const [activeBlockId, setActiveBlockId] = useState<string | null>(null);
  const [dirty, setDirty] = useState(false);
  const [loading, setLoading] = useState(true);
  const [darkMode, setDarkMode] = useState(true);
  const [toastMsg, setToastMsg] = useState<string | null>(null);
  const debounceRef = useRef<number | null>(null);

  const notify = useCallback((msg: string) => {
    setToastMsg(msg);
    window.setTimeout(() => {
      setToastMsg((cur) => (cur === msg ? null : cur));
    }, 2400);
  }, []);

  const toggleTheme = () => {
    const next = !darkMode;
    setDarkMode(next);
    const html = document.documentElement;
    html.classList.toggle('dark', next);
    html.setAttribute('data-theme', next ? 'dark' : 'light');
  };

  const openFile = useCallback(
    async (path: string, blockId?: string | null) => {
      try {
        const data = await studioApi.openFile(path, blockId);
        setFileData(data);
        setActiveBlockId(data.stageSnapshot?.activeBlockId ?? null);
        setDirty(false);
        if (data.fileKind === 'Script') setViewMode('source');
        else if (data.fileKind === 'Config') setViewMode((m) => (m === 'flow' ? 'visual' : m));
      } catch (err) {
        notify(`打开失败: ${(err as Error).message}`);
      }
    },
    [notify],
  );

  const loadProject = useCallback(
    async (selectPath?: string) => {
      setLoading(true);
      try {
        const proj = await studioApi.getProject();
        setProject(proj);
        const target =
          selectPath ||
          proj.files.find((f) => f.fileKind === 'Kojo')?.path ||
          proj.files.find((f) => f.fileKind === 'Config')?.path ||
          proj.files[0]?.path;
        if (target) await openFile(target);
      } catch (err) {
        notify(`加载项目失败: ${(err as Error).message}`);
      } finally {
        setLoading(false);
      }
    },
    [notify, openFile],
  );

  useEffect(() => {
    void loadProject();
  }, [loadProject]);

  const handleSelectBlock = useCallback(
    async (blockId: string) => {
      if (!fileData) return;
      setActiveBlockId(blockId);
      try {
        const updated = await studioApi.parseErk(fileData.path, fileData.source, blockId);
        setFileData(updated);
      } catch (err) {
        notify((err as Error).message);
      }
    },
    [fileData, notify],
  );

  const handleErkDocChange = useCallback(
    async (nextDoc: ErkVisualDocument, focusBlockId?: string | null) => {
      if (!fileData) return;
      setDirty(true);
      const targetBlock = focusBlockId ?? activeBlockId;
      try {
        const updated = await studioApi.serializeErk(fileData.path, nextDoc, targetBlock);
        setFileData(updated);
        setActiveBlockId(updated.stageSnapshot?.activeBlockId ?? targetBlock ?? null);
      } catch (err) {
        notify((err as Error).message);
      }
    },
    [activeBlockId, fileData, notify],
  );

  const handleErcDocChange = useCallback(
    async (nextDoc: ErcVisualDocument) => {
      if (!fileData) return;
      setDirty(true);
      try {
        const updated = await studioApi.serializeErc(fileData.path, nextDoc);
        setFileData(updated);
      } catch (err) {
        notify((err as Error).message);
      }
    },
    [fileData, notify],
  );

  const handleSourceChange = (nextSource: string) => {
    if (!fileData) return;
    setDirty(true);
    setFileData({ ...fileData, source: nextSource });
    if (debounceRef.current) window.clearTimeout(debounceRef.current);
    const curPath = fileData.path;
    const curKind = fileData.fileKind;
    debounceRef.current = window.setTimeout(async () => {
      try {
        const updated =
          curKind === 'Config'
            ? await studioApi.parseErc(curPath, nextSource)
            : await studioApi.parseErk(curPath, nextSource, activeBlockId);
        setFileData(updated);
      } catch {
        // 输入中间态容忍
      }
    }, 260);
  };

  const handleSave = useCallback(async () => {
    if (!fileData) return;
    try {
      const saved = await studioApi.saveFile(fileData.path, fileData.source, activeBlockId);
      setFileData(saved);
      setDirty(false);
      const refreshed = await studioApi.getProject();
      setProject(refreshed);
      notify(`已保存 ${fileData.path}`);
    } catch (err) {
      notify(`保存失败: ${(err as Error).message}`);
    }
  }, [activeBlockId, fileData, notify]);

  const handleCreateFile = async (kind: 'Config' | 'Kojo') => {
    const def = kind === 'Config' ? 'data/chara/new_chara.erc' : 'kojo/aria/new_scene.erk';
    const path = window.prompt(kind === 'Config' ? '新建角色 .erc 路径：' : '新建口上 .erk 路径：', def);
    if (!path?.trim()) return;
    try {
      await studioApi.createFile(path.trim(), kind);
      await loadProject(path.trim());
      notify(`已创建 ${path.trim()}`);
    } catch (err) {
      notify(`创建失败: ${(err as Error).message}`);
    }
  };

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
        e.preventDefault();
        void handleSave();
      }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [handleSave]);

  const flatErkBlockIds = useMemo(() => {
    const ids: string[] = [];
    const walk = (list?: ErkVisualBlock[] | null) => {
      for (const b of list || []) {
        ids.push(b.id);
        b.branches?.forEach((br) => walk(br.blocks));
        b.choices?.forEach((ch) => walk(ch.blocks));
      }
    };
    fileData?.erkDoc?.sections.forEach((s) => walk(s.blocks));
    return ids;
  }, [fileData?.erkDoc]);

  const handleStep = useCallback(
    (delta: number) => {
      if (flatErkBlockIds.length === 0) return;
      if (delta === 0) {
        void handleSelectBlock(flatErkBlockIds[0]);
        return;
      }
      const curIdx = Math.max(0, activeBlockId ? flatErkBlockIds.indexOf(activeBlockId) : 0);
      const nextIdx = Math.min(flatErkBlockIds.length - 1, Math.max(0, curIdx + delta));
      void handleSelectBlock(flatErkBlockIds[nextIdx]);
    },
    [activeBlockId, flatErkBlockIds, handleSelectBlock],
  );

  const errorCount = (fileData?.diagnostics || []).filter((d) => d.severity === 'Error').length;
  const warnCount = (fileData?.diagnostics || []).filter((d) => d.severity === 'Warning').length;

  const availableModes = useMemo(() => {
    if (fileData?.fileKind === 'Kojo') {
      return [
        { id: 'visual', label: '积木块', icon: Layers },
        { id: 'flow', label: '流程图', icon: GitFork },
        { id: 'source', label: '源码', icon: Code2 },
      ];
    }
    if (fileData?.fileKind === 'Config') {
      return [
        { id: 'visual', label: '角色表单', icon: Database },
        { id: 'source', label: '源码', icon: Code2 },
      ];
    }
    return [{ id: 'source', label: '源码', icon: Code2 }];
  }, [fileData?.fileKind]);

  return (
    <div className="flex flex-col min-h-screen lg:h-screen bg-background text-foreground lg:overflow-hidden">
      {/* 顶部 HeroUI 工具栏 */}
      <Surface className="flex flex-wrap items-center justify-between gap-3 px-4 py-2.5 border-b border-border shrink-0">
        <div className="flex items-center gap-2.5">
          <div className="size-8 rounded-lg bg-accent text-accent-foreground flex items-center justify-center font-black text-xs tracking-wider shadow-sm">
            ERA
          </div>
          <div>
            <div className="text-sm font-bold leading-tight">EraScript Studio</div>
            <div className="text-[11px] text-muted max-w-[260px] truncate">
              {project?.rootPath || '正在加载工作区...'}
            </div>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-2.5">
          {fileData && (
            <Chip size="sm" variant="soft" color="default" className="font-mono-code">
              {fileData.path}
              {dirty ? ' *' : ''}
            </Chip>
          )}

          {fileData && (
            <Tabs
              selectedKey={viewMode}
              onSelectionChange={(k) => setViewMode(String(k) as 'visual' | 'flow' | 'source')}
            >
              <Tabs.ListContainer>
                <Tabs.List aria-label="编辑视图切换" className="w-auto">
                  {availableModes.map((m) => {
                    const Icon = m.icon;
                    return (
                      <Tabs.Tab key={m.id} id={m.id} className="w-auto text-xs px-3 whitespace-nowrap shrink-0">
                        <span className="inline-flex items-center gap-1.5 whitespace-nowrap">
                          <Icon className="size-3.5 shrink-0" />
                          {m.label}
                        </span>
                        <Tabs.Indicator />
                      </Tabs.Tab>
                    );
                  })}
                </Tabs.List>
              </Tabs.ListContainer>
            </Tabs>
          )}
        </div>

        <div className="flex items-center gap-2">
          <Chip
            size="sm"
            variant="soft"
            color={errorCount > 0 ? 'danger' : warnCount > 0 ? 'warning' : 'success'}
          >
            {errorCount > 0
              ? `${errorCount} 错误 · ${warnCount} 警告`
              : fileData?.erkDoc
                ? `0 错误 · ${fileData.erkDoc.paraTranzCount} 词条`
                : `0 错误 · ${warnCount} 警告`}
          </Chip>

          <Button size="sm" variant="secondary" onPress={() => void handleCreateFile('Config')}>
            <Plus className="size-3.5" /> 新角色
          </Button>
          <Button size="sm" variant="secondary" onPress={() => void handleCreateFile('Kojo')}>
            <Plus className="size-3.5" /> 新口上
          </Button>
          <Button size="sm" variant="primary" isDisabled={!fileData} onPress={() => void handleSave()}>
            <Save className="size-3.5" /> 保存
          </Button>
          <Button size="sm" variant="ghost" isIconOnly aria-label="切换明暗主题" onPress={toggleTheme}>
            {darkMode ? <Sun className="size-4" /> : <Moon className="size-4" />}
          </Button>
        </div>
      </Surface>

      {/* 三栏主工作台（桌面三栏，移动端自适应流式） */}
      <div className="flex-1 min-h-0 flex flex-col lg:grid lg:grid-cols-[248px_1fr_410px] lg:overflow-hidden">
        {/* 左侧资源树 + 角色名册 */}
        <aside className="border-b lg:border-b-0 lg:border-r border-border bg-surface flex flex-col min-h-0 lg:overflow-hidden">
          <div className="px-3.5 py-2.5 border-b border-border flex items-center gap-2 text-[11px] font-bold uppercase tracking-wider text-muted">
            <FolderOpen className="size-3.5" /> 项目文件
          </div>

          <div className="max-h-56 lg:max-h-none lg:flex-1 overflow-y-auto p-2.5 flex flex-col gap-3">
            {loading && (
              <div className="flex items-center justify-center py-8">
                <Spinner size="sm" />
              </div>
            )}

            {(
              [
                { key: 'kojo', label: '口上脚本 (kojo/*.erk)', icon: BookOpen, color: 'accent' },
                { key: 'data', label: '角色与数据 (data/*.erc)', icon: Database, color: 'success' },
                { key: 'scripts', label: '逻辑脚本 (scripts/*.ers)', icon: FileCode, color: 'default' },
              ] as const
            ).map((grp) => {
              const items = (project?.files || []).filter((f) => f.group === grp.key);
              if (items.length === 0) return null;
              const Icon = grp.icon;
              return (
                <div key={grp.key} className="flex flex-col gap-1">
                  <div className="flex items-center justify-between px-2 py-1 text-[11px] font-semibold text-muted">
                    <span className="flex items-center gap-1.5">
                      <Icon className="size-3" /> {grp.label}
                    </span>
                    <span>{items.length}</span>
                  </div>
                  {items.map((f) => {
                    const active = f.path === fileData?.path;
                    return (
                      <Button
                        key={f.path}
                        size="sm"
                        variant={active ? 'secondary' : 'ghost'}
                        fullWidth
                        className={`justify-between px-2.5 text-xs ${active ? 'ring-1 ring-accent/50 font-semibold' : ''}`}
                        onPress={() => void openFile(f.path)}
                      >
                        <span className="truncate">{f.path}</span>
                      </Button>
                    );
                  })}
                </div>
              );
            })}
          </div>

          <Separator />

          <div className="px-3.5 py-2 border-b border-border text-[11px] font-bold uppercase tracking-wider text-muted">
            已登记角色 (.erc)
          </div>
          <div className="max-h-52 overflow-y-auto p-2.5 flex flex-col gap-1.5">
            {(project?.metadata.characters || []).map((c) => (
              <button
                key={c.key}
                type="button"
                onClick={() => void openFile(c.filePath)}
                className="w-full text-left rounded-lg border border-border bg-surface-secondary/60 hover:border-accent/60 p-2 transition-colors flex items-center gap-2.5 cursor-pointer"
              >
                <Avatar size="sm" color="accent">
                  <Avatar.Fallback>{(c.name || c.key).slice(0, 1)}</Avatar.Fallback>
                </Avatar>
                <div className="min-w-0 flex-1">
                  <div className="flex items-center justify-between text-xs font-bold">
                    <span className="truncate">{c.name || c.key}</span>
                    <span className="flex items-center gap-0.5 text-[11px] text-amber-400">
                      <Heart className="size-3" /> {c.favor}
                    </span>
                  </div>
                  <div className="text-[11px] text-muted truncate">
                    {c.key} · {c.talents.join(', ') || '基础模板'}
                  </div>
                </div>
              </button>
            ))}
          </div>
        </aside>

        {/* 中间主编辑画布 */}
        <main className="bg-background lg:overflow-y-auto p-4 min-h-0">
          {!fileData ? (
            <div className="text-center text-muted py-16 text-sm">
              从左侧选择一个 .erk 口上或 .erc 角色文件开始可视化编辑。
            </div>
          ) : viewMode === 'source' ? (
            <div className="h-full flex flex-col">
              <TextArea
                aria-label="源码编辑器"
                fullWidth
                variant="secondary"
                className="flex-1 min-h-[520px] font-mono-code text-[13px] leading-relaxed"
                value={fileData.source}
                onChange={(e) => handleSourceChange(e.target.value)}
              />
            </div>
          ) : fileData.fileKind === 'Kojo' && fileData.erkDoc ? (
            viewMode === 'flow' ? (
              <ErkFlowGraph
                graph={fileData.erkDoc.flowGraph}
                activeBlockId={activeBlockId}
                onSelectBlock={(id) => void handleSelectBlock(id)}
              />
            ) : (
              <ErkBlockEditor
                doc={fileData.erkDoc}
                metadata={project?.metadata || { characters: [], talents: [], locations: [], items: [], flags: [], expressions: [] }}
                activeBlockId={activeBlockId}
                onSelectBlock={(id) => void handleSelectBlock(id)}
                onChangeDoc={(doc, focusId) => void handleErkDocChange(doc, focusId)}
              />
            )
          ) : fileData.fileKind === 'Config' && fileData.ercDoc ? (
            <ErcFormEditor
              doc={fileData.ercDoc}
              metadata={project?.metadata || { characters: [], talents: [], locations: [], items: [], flags: [], expressions: [] }}
              onChangeDoc={(doc) => void handleErcDocChange(doc)}
            />
          ) : (
            <TextArea
              aria-label="源码编辑器"
              fullWidth
              variant="secondary"
              className="min-h-[520px] font-mono-code text-[13px]"
              value={fileData.source}
              onChange={(e) => handleSourceChange(e.target.value)}
            />
          )}
        </main>

        {/* 右侧 WebGAL 实时舞台预览 & 编译器检查器 */}
        <aside className="border-t lg:border-t-0 lg:border-l border-border bg-surface flex flex-col min-h-0 lg:overflow-hidden">
          <StagePreviewPane
            fileKind={fileData?.fileKind}
            snapshot={fileData?.stageSnapshot}
            diagnostics={fileData?.diagnostics || []}
            compiledLua={fileData?.compiledLua || ''}
            inspectorTab={inspectorTab}
            onInspectorTabChange={setInspectorTab}
            onStep={handleStep}
            onSelectBlock={(id) => void handleSelectBlock(id)}
          />
        </aside>
      </div>

      {/* 轻量 Toast 提示 */}
      {toastMsg && (
        <div className="fixed bottom-4 right-4 z-50 rounded-xl border border-accent/60 bg-surface px-4 py-2 text-xs font-semibold shadow-xl">
          {toastMsg}
        </div>
      )}
    </div>
  );
}
