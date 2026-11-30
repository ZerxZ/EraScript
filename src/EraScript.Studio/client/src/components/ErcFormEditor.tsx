import { Button, Card, Chip, Input, Label, Separator, Switch, TextArea } from '@heroui/react';
import { Plus, Trash2 } from 'lucide-react';
import type { ErcFieldItem, ErcVisualDocument, StudioProjectMetadata } from '../types';

interface ErcFormEditorProps {
  doc: ErcVisualDocument;
  metadata: StudioProjectMetadata;
  onChangeDoc: (nextDoc: ErcVisualDocument) => void;
}

function cloneErc(doc: ErcVisualDocument): ErcVisualDocument {
  return JSON.parse(JSON.stringify(doc)) as ErcVisualDocument;
}

export function ErcFormEditor({ doc, metadata, onChangeDoc }: ErcFormEditorProps) {
  const allTalents = metadata.talents || [];

  const mutate = (fn: (draft: ErcVisualDocument) => void) => {
    const draft = cloneErc(doc);
    fn(draft);
    onChangeDoc(draft);
  };

  const renderFields = (
    fields: ErcFieldItem[],
    getTargetFields: (draft: ErcVisualDocument) => ErcFieldItem[],
  ) => (
    <div className="flex flex-col gap-2.5">
      {fields.map((f, fi) => {
        const isTalentArray =
          (f.key === 'talents' || f.key === 'add_talents' || f.key === 'remove_talents') &&
          f.valueType === 'string_array';

        return (
          <div
            key={`${f.key}_${fi}`}
            className="grid grid-cols-1 sm:grid-cols-[130px_1fr_auto] gap-2 items-start"
          >
            <div className="font-mono-code text-xs text-muted pt-2">{f.key}</div>

            <div>
              {isTalentArray ? (
                <div className="flex flex-wrap gap-1.5 pt-0.5">
                  {(() => {
                    const selected = new Set(f.arrayValues || []);
                    const union = allTalents.filter((t) => !t.kind || t.kind === 'bool');
                    selected.forEach((s) => {
                      if (!union.some((t) => t.key === s)) {
                        union.push({ key: s, name: s, desc: '' });
                      }
                    });
                    return union.map((t) => {
                      const active = selected.has(t.key);
                      return (
                        <Button
                          key={t.key}
                          size="sm"
                          variant={active ? 'primary' : 'tertiary'}
                          className="h-7 px-2.5 text-xs rounded-full"
                          onPress={() =>
                            mutate((d) => {
                              const cur = new Set(getTargetFields(d)[fi].arrayValues || []);
                              if (cur.has(t.key)) cur.delete(t.key);
                              else cur.add(t.key);
                              getTargetFields(d)[fi].arrayValues = [...cur];
                            })
                          }
                        >
                          {t.name && t.name !== t.key ? `${t.name} (${t.key})` : t.key}
                        </Button>
                      );
                    });
                  })()}
                </div>
              ) : f.valueType === 'number' ? (
                <Input
                  aria-label={f.key}
                  type="number"
                  fullWidth
                  variant="secondary"
                  className="font-mono-code text-xs"
                  defaultValue={String(f.numberValue ?? 0)}
                  key={`${f.key}_num_${f.numberValue}`}
                  onBlur={(e) => {
                    const n = Number(e.target.value);
                    if (!Number.isNaN(n) && n !== f.numberValue) {
                      mutate((d) => {
                        getTargetFields(d)[fi].numberValue = n;
                      });
                    }
                  }}
                />
              ) : f.valueType === 'bool' ? (
                <div className="pt-1.5">
                  <Switch
                    isSelected={Boolean(f.boolValue)}
                    onChange={(checked) =>
                      mutate((d) => {
                        getTargetFields(d)[fi].boolValue = checked;
                      })
                    }
                  >
                    <Switch.Control>
                      <Switch.Thumb />
                    </Switch.Control>
                    <Label className="text-xs font-mono-code">
                      {f.boolValue ? 'true' : 'false'}
                    </Label>
                  </Switch>
                </div>
              ) : f.valueType === 'string' ? (
                f.key === 'bio' || f.key === 'desc' || (f.stringValue || '').length > 42 ? (
                  <TextArea
                    aria-label={f.key}
                    fullWidth
                    variant="secondary"
                    rows={2}
                    defaultValue={f.stringValue || ''}
                    key={`${f.key}_str_${f.stringValue}`}
                    onBlur={(e) => {
                      if (e.target.value !== (f.stringValue || '')) {
                        mutate((d) => {
                          getTargetFields(d)[fi].stringValue = e.target.value;
                        });
                      }
                    }}
                  />
                ) : (
                  <Input
                    aria-label={f.key}
                    fullWidth
                    variant="secondary"
                    defaultValue={f.stringValue || ''}
                    key={`${f.key}_str_${f.stringValue}`}
                    onBlur={(e) => {
                      if (e.target.value !== (f.stringValue || '')) {
                        mutate((d) => {
                          getTargetFields(d)[fi].stringValue = e.target.value;
                        });
                      }
                    }}
                  />
                )
              ) : f.valueType === 'string_array' ? (
                <Input
                  aria-label={f.key}
                  fullWidth
                  variant="secondary"
                  className="font-mono-code text-xs"
                  defaultValue={(f.arrayValues || []).join(', ')}
                  key={`${f.key}_arr_${(f.arrayValues || []).join(',')}`}
                  onBlur={(e) => {
                    const next = e.target.value
                      .split(',')
                      .map((x) => x.trim())
                      .filter(Boolean);
                    mutate((d) => {
                      getTargetFields(d)[fi].arrayValues = next;
                    });
                  }}
                />
              ) : (
                <Input
                  aria-label={f.key}
                  fullWidth
                  variant="secondary"
                  className="font-mono-code text-xs"
                  defaultValue={f.rawExpr || ''}
                  key={`${f.key}_raw_${f.rawExpr}`}
                  onBlur={(e) => {
                    if (e.target.value !== (f.rawExpr || '')) {
                      mutate((d) => {
                        getTargetFields(d)[fi].rawExpr = e.target.value;
                      });
                    }
                  }}
                />
              )}
            </div>

            <Button
              size="sm"
              variant="danger-soft"
              isIconOnly
              aria-label="删除字段"
              onPress={() =>
                mutate((d) => {
                  getTargetFields(d).splice(fi, 1);
                })
              }
            >
              <Trash2 className="size-3.5" />
            </Button>
          </div>
        );
      })}
    </div>
  );

  return (
    <div className="flex flex-col gap-4">
      {(doc.includes.length > 0 || doc.defaults.length > 0) && (
        <Card className="border border-border bg-surface">
          <Card.Header className="flex flex-row items-center justify-between pb-2">
            <Card.Title className="text-sm font-bold">模板继承与公共默认值</Card.Title>
            <div className="flex flex-wrap gap-1.5">
              {doc.includes.map((inc) => (
                <Chip key={inc} size="sm" variant="soft" color="accent" className="font-mono-code">
                  include "{inc}"
                </Chip>
              ))}
            </div>
          </Card.Header>
          {doc.defaults.length > 0 && (
            <>
              <Separator />
              <Card.Content className="pt-3">
                {renderFields(doc.defaults, (d) => d.defaults)}
              </Card.Content>
            </>
          )}
        </Card>
      )}

      {doc.blocks.map((blk, bi) => (
        <Card key={blk.id} className="border border-border bg-surface">
          <Card.Header className="flex flex-row items-center justify-between gap-2 pb-2">
            <div className="flex items-center gap-2">
              <Chip size="sm" variant="soft" color="success" className="font-mono-code">
                {blk.kind}
              </Chip>
              <Input
                aria-label="数据块 Key"
                variant="secondary"
                className="w-44 font-mono-code font-bold text-xs"
                defaultValue={blk.key}
                key={`${blk.id}_${blk.key}`}
                onBlur={(e) => {
                  if (e.target.value !== blk.key) {
                    mutate((d) => {
                      d.blocks[bi].key = e.target.value;
                    });
                  }
                }}
              />
            </div>

            <div className="flex items-center gap-1.5">
              <Button
                size="sm"
                variant="secondary"
                onPress={() => {
                  const k = window.prompt('请输入新字段名（例如 nickname / favor / price）：');
                  if (!k) return;
                  mutate((d) => {
                    d.blocks[bi].fields.push({ key: k.trim(), valueType: 'string', stringValue: '' });
                  });
                }}
              >
                <Plus className="size-3.5" /> 字段
              </Button>
              <Button
                size="sm"
                variant="danger-soft"
                isIconOnly
                aria-label="删除数据块"
                onPress={() =>
                  mutate((d) => {
                    d.blocks.splice(bi, 1);
                  })
                }
              >
                <Trash2 className="size-3.5" />
              </Button>
            </div>
          </Card.Header>

          <Separator />

          <Card.Content className="pt-3">
            {renderFields(blk.fields, (d) => d.blocks[bi].fields)}
          </Card.Content>
        </Card>
      ))}

      <Card className="border border-dashed border-border bg-surface/50">
        <Card.Content className="flex flex-row flex-wrap items-center gap-2 py-3">
          <span className="text-xs text-muted mr-1">追加新数据块：</span>
          {['chara', 'talent', 'item', 'flag', 'location', 'game'].map((kind) => (
            <Button
              key={kind}
              size="sm"
              variant="secondary"
              onPress={() => {
                const key = window.prompt(`请输入新 ${kind} 的英文 Key：`, `new_${kind}`);
                if (!key) return;
                const fields: ErcFieldItem[] =
                  kind === 'chara'
                    ? [
                        { key: 'id', valueType: 'number', numberValue: 1099 },
                        { key: 'name', valueType: 'string', stringValue: key },
                        { key: 'call_name', valueType: 'string', stringValue: key },
                        { key: 'bio', valueType: 'string', stringValue: '' },
                        { key: 'add_talents', valueType: 'string_array', arrayValues: [] },
                        { key: 'favor', valueType: 'number', numberValue: 0 },
                      ]
                    : [
                        { key: 'name', valueType: 'string', stringValue: key },
                        { key: 'desc', valueType: 'string', stringValue: '' },
                      ];
                mutate((d) => {
                  d.blocks.push({ id: `erc_${Date.now()}`, kind, key: key.trim(), line: 0, fields });
                });
              }}
            >
              <Plus className="size-3.5" /> {kind}
            </Button>
          ))}
        </Card.Content>
      </Card>
    </div>
  );
}
