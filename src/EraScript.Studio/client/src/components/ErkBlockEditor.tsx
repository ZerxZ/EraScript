import {
  Button,
  Card,
  Chip,
  Input,
  ListBox,
  Select,
  Separator,
  TextArea,
} from '@heroui/react';
import {
  ArrowDown,
  ArrowUp,
  CornerDownRight,
  GitBranch,
  ListChecks,
  MessageSquare,
  Plus,
  Sparkles,
  TextQuote,
  Trash2,
} from 'lucide-react';
import type {
  ErkBlockKind,
  ErkVisualBlock,
  ErkVisualDocument,
  StudioProjectMetadata,
} from '../types';

interface ErkBlockEditorProps {
  doc: ErkVisualDocument;
  metadata: StudioProjectMetadata;
  activeBlockId: string | null;
  onSelectBlock: (blockId: string) => void;
  onChangeDoc: (nextDoc: ErkVisualDocument, focusBlockId?: string | null) => void;
}

const KIND_META: Record<string, { label: string; border: string; chipColor: 'accent' | 'default' | 'warning' | 'success' | 'danger' }> = {
  dialogue: { label: '对话台词', border: 'border-l-sky-400', chipColor: 'accent' },
  narration: { label: '旁白文本', border: 'border-l-slate-400', chipColor: 'default' },
  action: { label: '@DO 演出/动作', border: 'border-l-amber-400', chipColor: 'warning' },
  action_block: { label: '@DO 代码块', border: 'border-l-amber-400', chipColor: 'warning' },
  condition: { label: '@IF / @ELSE 分支', border: 'border-l-emerald-400', chipColor: 'success' },
  choice_group: { label: '@CHOICE 选项组', border: 'border-l-rose-400', chipColor: 'danger' },
  return: { label: '@RETURN 结束', border: 'border-l-violet-400', chipColor: 'accent' },
  comment: { label: '注释', border: 'border-l-zinc-500', chipColor: 'default' },
};

function cloneDoc(doc: ErkVisualDocument): ErkVisualDocument {
  return JSON.parse(JSON.stringify(doc)) as ErkVisualDocument;
}

function makeNewBlock(kind: ErkBlockKind, defaultSpeaker?: string | null): ErkVisualBlock {
  const id = `new_${Date.now()}_${Math.floor(Math.random() * 1000)}`;
  switch (kind) {
    case 'dialogue':
      return { id, kind, line: 0, speaker: defaultSpeaker || '', expression: 'smile', text: '新台词内容……' };
    case 'narration':
      return { id, kind, line: 0, text: '新的旁白描写。' };
    case 'action':
      return { id, kind, line: 0, code: 'world.dp += 10' };
    case 'return':
      return { id, kind, line: 0, code: 'true' };
    case 'condition':
      return {
        id,
        kind,
        line: 0,
        branches: [
          {
            id: `${id}_if`,
            condition: `${defaultSpeaker || 'self'}.favor >= 30`,
            line: 0,
            blocks: [makeNewBlock('dialogue', defaultSpeaker)],
          },
          { id: `${id}_else`, condition: null, line: 0, blocks: [] },
        ],
      };
    case 'choice_group':
      return {
        id,
        kind,
        line: 0,
        choices: [
          {
            id: `${id}_c1`,
            choiceId: 'opt_a',
            label: '选项 A',
            line: 0,
            blocks: [makeNewBlock('dialogue', defaultSpeaker)],
          },
          { id: `${id}_c2`, choiceId: 'opt_b', label: '选项 B', line: 0, blocks: [] },
        ],
      };
    default:
      return { id, kind: 'narration', line: 0, text: '' };
  }
}

export function ErkBlockEditor({
  doc,
  metadata,
  activeBlockId,
  onSelectBlock,
  onChangeDoc,
}: ErkBlockEditorProps) {
  const chars = metadata.characters || [];
  const exprs = metadata.expressions.length > 0
    ? metadata.expressions
    : ['normal', 'smile', 'happy', 'surprised', 'blush', 'excited', 'smirk'];

  const mutate = (fn: (draft: ErkVisualDocument) => void, focusId?: string | null) => {
    const draft = cloneDoc(doc);
    fn(draft);
    onChangeDoc(draft, focusId);
  };

  const renderBlockList = (
    blocks: ErkVisualBlock[],
    getTargetList: (draft: ErkVisualDocument) => ErkVisualBlock[],
  ) => {
    return (
      <div className="flex flex-col gap-2.5">
        {blocks.map((blk, idx) => {
          const meta = KIND_META[blk.kind] ?? KIND_META.narration;
          const isSelected = blk.id === activeBlockId;

          const speakerOptions = [
            { id: '__default__', label: `(默认 ${doc.boundCharacter || 'self'})` },
            ...chars.map((c) => ({ id: c.key, label: `${c.name} (${c.key})` })),
          ];
          if (blk.speaker && !chars.some((c) => c.key === blk.speaker)) {
            speakerOptions.push({ id: blk.speaker, label: blk.speaker });
          }

          const exprOptions = exprs.map((e) => ({ id: e, label: e }));
          if (blk.expression && !exprs.includes(blk.expression)) {
            exprOptions.push({ id: blk.expression, label: `${blk.expression} (未登记!)` });
          }

          return (
            <div
              key={blk.id}
              onClick={(e) => {
                e.stopPropagation();
                onSelectBlock(blk.id);
              }}
              className={`rounded-xl border border-border bg-surface-secondary/70 p-3 border-l-4 transition-all cursor-pointer ${meta.border} ${
                isSelected ? 'ring-2 ring-accent/60 bg-surface-secondary' : 'hover:border-accent/50'
              }`}
            >
              {/* 积木块顶栏 */}
              <div className="flex items-center justify-between gap-2 mb-2">
                <div className="flex items-center gap-2">
                  <Chip size="sm" variant="soft" color={meta.chipColor}>
                    {meta.label}
                  </Chip>
                  <span className="font-mono-code text-[11px] text-muted">L{blk.line || '?'}</span>
                </div>
                <div className="flex items-center gap-1" onClick={(e) => e.stopPropagation()}>
                  <Button
                    size="sm"
                    variant="ghost"
                    isIconOnly
                    aria-label="上移"
                    isDisabled={idx === 0}
                    onPress={() =>
                      mutate((d) => {
                        const list = getTargetList(d);
                        [list[idx - 1], list[idx]] = [list[idx], list[idx - 1]];
                      }, blk.id)
                    }
                  >
                    <ArrowUp className="size-3.5" />
                  </Button>
                  <Button
                    size="sm"
                    variant="ghost"
                    isIconOnly
                    aria-label="下移"
                    isDisabled={idx === blocks.length - 1}
                    onPress={() =>
                      mutate((d) => {
                        const list = getTargetList(d);
                        [list[idx + 1], list[idx]] = [list[idx], list[idx + 1]];
                      }, blk.id)
                    }
                  >
                    <ArrowDown className="size-3.5" />
                  </Button>
                  <Button
                    size="sm"
                    variant="danger-soft"
                    isIconOnly
                    aria-label="删除"
                    onPress={() =>
                      mutate((d) => {
                        getTargetList(d).splice(idx, 1);
                      })
                    }
                  >
                    <Trash2 className="size-3.5" />
                  </Button>
                </div>
              </div>

              {/* 积木块主体 */}
              <div onClick={(e) => e.stopPropagation()}>
                {blk.kind === 'dialogue' && (
                  <div className="flex flex-col gap-2">
                    <div className="grid grid-cols-1 sm:grid-cols-2 gap-2">
                      <Select
                        aria-label="角色"
                        variant="secondary"
                        value={blk.speaker || '__default__'}
                        onChange={(val) => {
                          const key = String(val ?? '');
                          mutate((d) => {
                            getTargetList(d)[idx].speaker = key === '__default__' ? '' : key;
                          }, blk.id);
                        }}
                      >
                        <Select.Trigger>
                          <Select.Value />
                          <Select.Indicator />
                        </Select.Trigger>
                        <Select.Popover>
                          <ListBox>
                            {speakerOptions.map((opt) => (
                              <ListBox.Item key={opt.id} id={opt.id} textValue={opt.label}>
                                {opt.label}
                              </ListBox.Item>
                            ))}
                          </ListBox>
                        </Select.Popover>
                      </Select>

                      <Select
                        aria-label="表情"
                        variant="secondary"
                        value={blk.expression || 'normal'}
                        onChange={(val) => {
                          const key = String(val ?? 'normal');
                          mutate((d) => {
                            getTargetList(d)[idx].expression = key;
                          }, blk.id);
                        }}
                      >
                        <Select.Trigger>
                          <Select.Value />
                          <Select.Indicator />
                        </Select.Trigger>
                        <Select.Popover>
                          <ListBox>
                            {exprOptions.map((opt) => (
                              <ListBox.Item key={opt.id} id={opt.id} textValue={opt.label}>
                                {opt.label}
                              </ListBox.Item>
                            ))}
                          </ListBox>
                        </Select.Popover>
                      </Select>
                    </div>

                    <TextArea
                      aria-label="台词内容"
                      fullWidth
                      variant="secondary"
                      rows={2}
                      defaultValue={blk.text || ''}
                      key={`${blk.id}_${blk.text}`}
                      onBlur={(e) => {
                        if (e.target.value !== (blk.text || '')) {
                          mutate((d) => {
                            getTargetList(d)[idx].text = e.target.value;
                          }, blk.id);
                        }
                      }}
                    />

                    <div className="flex flex-wrap gap-1.5">
                      {[
                        { tag: '[-]', label: '[-] 停顿' },
                        { tag: '[>]', label: '[>] 续行' },
                        { tag: '[shake]', label: '[shake] 震动' },
                        { tag: '{player}', label: '{player} 玩家名' },
                      ].map((item) => (
                        <Button
                          key={item.tag}
                          size="sm"
                          variant="tertiary"
                          className="h-6 px-2 text-[11px] font-mono-code"
                          onPress={() =>
                            mutate((d) => {
                              getTargetList(d)[idx].text = (getTargetList(d)[idx].text || '') + item.tag;
                            }, blk.id)
                          }
                        >
                          + {item.label}
                        </Button>
                      ))}
                    </div>
                  </div>
                )}

                {(blk.kind === 'narration' || blk.kind === 'comment') && (
                  <TextArea
                    aria-label="旁白内容"
                    fullWidth
                    variant="secondary"
                    rows={2}
                    defaultValue={blk.text || ''}
                    key={`${blk.id}_${blk.text}`}
                    onBlur={(e) => {
                      if (e.target.value !== (blk.text || '')) {
                        mutate((d) => {
                          getTargetList(d)[idx].text = e.target.value;
                        }, blk.id);
                      }
                    }}
                  />
                )}

                {(blk.kind === 'action' || blk.kind === 'action_block' || blk.kind === 'return') && (
                  <div className="flex flex-col gap-2">
                    <TextArea
                      aria-label="代码"
                      fullWidth
                      variant="secondary"
                      className="font-mono-code text-xs"
                      rows={blk.kind === 'action_block' ? 3 : 1}
                      defaultValue={blk.code || ''}
                      key={`${blk.id}_${blk.code}`}
                      onBlur={(e) => {
                        if (e.target.value !== (blk.code || '')) {
                          mutate((d) => {
                            getTargetList(d)[idx].code = e.target.value;
                          }, blk.id);
                        }
                      }}
                    />
                    {blk.kind === 'action' && (
                      <div className="flex flex-wrap gap-1.5">
                        {[
                          { label: '转场背景', code: 'trans("fade", { time: 1.0, bg: "starlight_counter" })' },
                          { label: '切换 BGM', code: 'bgm("morning_bossa")' },
                          { label: '好感 +10', code: `${doc.boundCharacter || 'self'}.favor += 10` },
                        ].map((p) => (
                          <Button
                            key={p.label}
                            size="sm"
                            variant="tertiary"
                            className="h-6 px-2 text-[11px]"
                            onPress={() =>
                              mutate((d) => {
                                getTargetList(d)[idx].code = p.code;
                              }, blk.id)
                            }
                          >
                            预设: {p.label}
                          </Button>
                        ))}
                      </div>
                    )}
                  </div>
                )}

                {blk.kind === 'condition' && (
                  <div className="flex flex-col gap-2.5 pl-3 border-l-2 border-dashed border-emerald-500/35 mt-1">
                    {(blk.branches || []).map((br, bi) => {
                      const isElse = !br.condition && bi > 0;
                      return (
                        <div key={br.id} className="rounded-lg border border-border bg-background/60 p-2.5 flex flex-col gap-2">
                          <div className="flex items-center gap-2">
                            <Chip size="sm" variant="soft" color="success">
                              {bi === 0 ? '@IF' : isElse ? '@ELSE' : '@ELSEIF'}
                            </Chip>
                            {!isElse && (
                              <Input
                                aria-label="条件表达式"
                                variant="secondary"
                                className="flex-1 font-mono-code text-xs"
                                defaultValue={br.condition || ''}
                                key={`${br.id}_${br.condition}`}
                                onBlur={(e) => {
                                  if (e.target.value !== (br.condition || '')) {
                                    mutate((d) => {
                                      getTargetList(d)[idx].branches![bi].condition = e.target.value;
                                    }, blk.id);
                                  }
                                }}
                              />
                            )}
                            <Button
                              size="sm"
                              variant="tertiary"
                              onPress={() => {
                                const nb = makeNewBlock('dialogue', doc.boundCharacter);
                                mutate((d) => {
                                  getTargetList(d)[idx].branches![bi].blocks.push(nb);
                                }, nb.id);
                              }}
                            >
                              <Plus className="size-3" /> 对话
                            </Button>
                          </div>
                          {renderBlockList(br.blocks, (d) => getTargetList(d)[idx].branches![bi].blocks)}
                        </div>
                      );
                    })}
                  </div>
                )}

                {blk.kind === 'choice_group' && (
                  <div className="flex flex-col gap-2.5 pl-3 border-l-2 border-dashed border-rose-500/35 mt-1">
                    {(blk.choices || []).map((ch, ci) => (
                      <div key={ch.id} className="rounded-lg border border-rose-500/25 bg-background/60 p-2.5 flex flex-col gap-2">
                        <div className="flex items-center justify-between gap-2">
                          <Chip size="sm" variant="soft" color="danger">
                            选项 #{ci + 1}
                          </Chip>
                          <div className="flex items-center gap-1">
                            <Button
                              size="sm"
                              variant="tertiary"
                              onPress={() => {
                                const nb = makeNewBlock('dialogue', doc.boundCharacter);
                                mutate((d) => {
                                  getTargetList(d)[idx].choices![ci].blocks.push(nb);
                                }, nb.id);
                              }}
                            >
                              + 台词
                            </Button>
                            <Button
                              size="sm"
                              variant="tertiary"
                              onPress={() => {
                                const nb = makeNewBlock('action', doc.boundCharacter);
                                mutate((d) => {
                                  getTargetList(d)[idx].choices![ci].blocks.push(nb);
                                }, nb.id);
                              }}
                            >
                              + @DO
                            </Button>
                            <Button
                              size="sm"
                              variant="danger-soft"
                              isIconOnly
                              aria-label="删除选项"
                              onPress={() =>
                                mutate((d) => {
                                  getTargetList(d)[idx].choices!.splice(ci, 1);
                                }, blk.id)
                              }
                            >
                              <Trash2 className="size-3.5" />
                            </Button>
                          </div>
                        </div>

                        <div className="grid grid-cols-1 sm:grid-cols-3 gap-2">
                          <Input
                            aria-label="选项 ID"
                            variant="secondary"
                            className="font-mono-code text-xs"
                            placeholder="id"
                            defaultValue={ch.choiceId || ''}
                            key={`${ch.id}_id_${ch.choiceId}`}
                            onBlur={(e) => {
                              if (e.target.value !== (ch.choiceId || '')) {
                                mutate((d) => {
                                  getTargetList(d)[idx].choices![ci].choiceId = e.target.value;
                                }, blk.id);
                              }
                            }}
                          />
                          <Input
                            aria-label="选项文案"
                            variant="secondary"
                            className="sm:col-span-2 text-xs"
                            placeholder="选项显示文案"
                            defaultValue={ch.label || ''}
                            key={`${ch.id}_lbl_${ch.label}`}
                            onBlur={(e) => {
                              if (e.target.value !== (ch.label || '')) {
                                mutate((d) => {
                                  getTargetList(d)[idx].choices![ci].label = e.target.value;
                                }, blk.id);
                              }
                            }}
                          />
                        </div>

                        <div className="grid grid-cols-1 sm:grid-cols-3 gap-2">
                          <Input
                            aria-label="WHEN 条件"
                            variant="secondary"
                            className="font-mono-code text-xs"
                            placeholder="WHEN 显示条件"
                            defaultValue={ch.when || ''}
                            key={`${ch.id}_w_${ch.when}`}
                            onBlur={(e) => {
                              const next = e.target.value || null;
                              if (next !== (ch.when || null)) {
                                mutate((d) => {
                                  getTargetList(d)[idx].choices![ci].when = next;
                                }, blk.id);
                              }
                            }}
                          />
                          <Input
                            aria-label="LOCK 条件"
                            variant="secondary"
                            className="font-mono-code text-xs"
                            placeholder="LOCK 锁定条件"
                            defaultValue={ch.lock || ''}
                            key={`${ch.id}_l_${ch.lock}`}
                            onBlur={(e) => {
                              const next = e.target.value || null;
                              if (next !== (ch.lock || null)) {
                                mutate((d) => {
                                  getTargetList(d)[idx].choices![ci].lock = next;
                                }, blk.id);
                              }
                            }}
                          />
                          <Input
                            aria-label="REASON 提示"
                            variant="secondary"
                            className="text-xs"
                            placeholder="REASON 锁定提示"
                            defaultValue={ch.reason || ''}
                            key={`${ch.id}_r_${ch.reason}`}
                            onBlur={(e) => {
                              const next = e.target.value || null;
                              if (next !== (ch.reason || null)) {
                                mutate((d) => {
                                  getTargetList(d)[idx].choices![ci].reason = next;
                                }, blk.id);
                              }
                            }}
                          />
                        </div>

                        {renderBlockList(ch.blocks, (d) => getTargetList(d)[idx].choices![ci].blocks)}
                      </div>
                    ))}

                    <Button
                      size="sm"
                      variant="secondary"
                      className="self-start"
                      onPress={() =>
                        mutate((d) => {
                          const list = getTargetList(d)[idx].choices!;
                          list.push({
                            id: `ch_${Date.now()}`,
                            choiceId: `opt_${list.length + 1}`,
                            label: '新选项',
                            line: 0,
                            blocks: [],
                          });
                        }, blk.id)
                      }
                    >
                      <Plus className="size-3.5" /> 添加选项分支
                    </Button>
                  </div>
                )}
              </div>
            </div>
          );
        })}
      </div>
    );
  };

  return (
    <div className="flex flex-col gap-4">
      {doc.sections.map((sec, secIdx) => (
        <Card key={sec.id} className="border border-border bg-surface">
          <Card.Header className="flex flex-row items-center justify-between gap-2 pb-2">
            <div className="flex flex-wrap items-center gap-2">
              {sec.attributes.map((a, ai) => {
                const args = a.arguments
                  .map((arg) => (arg.name ? `${arg.name}: ${arg.value}` : arg.value))
                  .join(', ');
                return (
                  <Chip key={ai} size="sm" variant="soft" color="accent" className="font-mono-code">
                    @{a.name}
                    {args ? `(${args})` : ''}
                  </Chip>
                );
              })}
              <Card.Title className="text-sm font-bold">@KOJO {sec.name}</Card.Title>
            </div>
            <span className="font-mono-code text-xs text-muted">
              角色: {doc.boundCharacter || 'self'} · L{sec.startLine}
            </span>
          </Card.Header>

          <Separator />

          <Card.Content className="pt-3">
            {renderBlockList(sec.blocks, (d) => d.sections[secIdx].blocks)}
          </Card.Content>

          <Card.Footer className="flex flex-row flex-wrap items-center gap-1.5 pt-2 border-t border-border">
            {(
              [
                { kind: 'dialogue', label: '对话', icon: MessageSquare },
                { kind: 'narration', label: '旁白', icon: TextQuote },
                { kind: 'action', label: '@DO 动作', icon: Sparkles },
                { kind: 'condition', label: '@IF 条件', icon: GitBranch },
                { kind: 'choice_group', label: '@CHOICE 选项', icon: ListChecks },
                { kind: 'return', label: '@RETURN', icon: CornerDownRight },
              ] as const
            ).map((btn) => {
              const Icon = btn.icon;
              return (
                <Button
                  key={btn.kind}
                  size="sm"
                  variant="secondary"
                  onPress={() => {
                    const nb = makeNewBlock(btn.kind, doc.boundCharacter);
                    mutate((d) => {
                      d.sections[secIdx].blocks.push(nb);
                    }, nb.id);
                  }}
                >
                  <Icon className="size-3.5" /> + {btn.label}
                </Button>
              );
            })}
          </Card.Footer>
        </Card>
      ))}
    </div>
  );
}
