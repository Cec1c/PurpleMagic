import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'launcher_controller.dart';
import 'diagnostics_panel.dart';

class DoctorPanel extends StatefulWidget {
  const DoctorPanel({
    super.key,
    required this.model,
    this.lastFailureStage,
    this.lastFailureCode,
  });
  final LauncherController model;
  final String? lastFailureStage, lastFailureCode;
  @override
  State<DoctorPanel> createState() => _DoctorPanelState();
}

class _DoctorPanelState extends State<DoctorPanel> {
  static const channel = MethodChannel('dnf90.preview/window');
  String feedback = '', exported = '';
  bool working = false, confirming = false;
  final actions = const {
    'firewall_allow': '添加专用放行规则',
    'firewall_undo': '撤销自建规则',
    'close_processes': '检查并关闭游戏进程',
    'clean_cache': '恢复事务与隔离缓存',
    'reset_config': '备份并重置 DNF.cfg',
    'repair_client': '深度校验并修复',
    'export_bundle': '导出诊断包',
    'open_security': '打开 Windows 安全中心',
    'copy_path': '复制客户端路径',
  };
  @override
  void initState() {
    super.initState();
    if (widget.model.doctor.isEmpty || widget.lastFailureStage != null) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted) unawaited(run());
      });
    }
  }

  Future<void> run() async {
    await widget.model.diagnosticAction('doctorRun', {
      if (widget.lastFailureStage != null)
        'lastFailureStage': widget.lastFailureStage,
      if (widget.lastFailureCode != null)
        'lastFailureCode': widget.lastFailureCode,
    });
  }

  Future<bool> confirm(String title, String message) async {
    setState(() => confirming = true);
    try {
      return await showDialog<bool>(
            context: context,
            barrierDismissible: false,
            builder: (context) => AlertDialog(
              title: Text(title),
              content: SingleChildScrollView(child: Text(message)),
              actions: [
                TextButton(
                  onPressed: () => Navigator.pop(context, false),
                  child: const Text('取消'),
                ),
                FilledButton(
                  key: const Key('doctor-confirm'),
                  onPressed: () => Navigator.pop(context, true),
                  child: const Text('确认执行'),
                ),
              ],
            ),
          ) ==
          true;
    } finally {
      if (mounted) setState(() => confirming = false);
    }
  }

  Future<void> deepCapture(bool enabled) async {
    if (enabled &&
        !await confirm(
          '开启后续启动的闪退深度抓栈？',
          '将记录启动、连接和服务器提供的角色信息，并在后续游戏启动时读取异常寄存器、调用栈及最多 64 字节代码。权限不足时 Windows 会请求管理员授权。日志保存在本机，仅由你手动导出。',
        )) {
      return;
    }
    if (!mounted) return;
    await widget.model.diagnosticPreferences(
      deepCapture: enabled,
      enabled: enabled ? true : null,
      consent: enabled ? 3 : null,
    );
  }

  Future<void> act(String action) async {
    if (working || widget.model.diagnosticBusy) return;
    setState(() {
      working = true;
      feedback = '';
    });
    try {
      if (action == 'export_bundle') {
        await export();
        return;
      }
      if (action == 'open_security') {
        await channel.invokeMethod<void>('openWindowsSecurity');
        return;
      }
      if (action == 'copy_path') {
        await Clipboard.setData(
          ClipboardData(text: widget.model.clientDirectory),
        );
        return;
      }
      if (action != 'close_processes') {
        final details = switch (action) {
          'reset_config' => '原配置会完整备份。频道、画面和按键设置会重置，请先退出游戏。',
          'repair_client' => '将按本服签名清单深度校验并补全客户端，可能需要下载文件。请先退出游戏。',
          'clean_cache' => '将恢复更新事务，并隔离可确认无人使用的孤儿缓存；隔离文件保留供回退。请先退出游戏。',
          'firewall_allow' => 'Windows 将请求管理员授权，为当前已签名客户端添加专用放行规则。',
          'firewall_undo' => 'Windows 将请求管理员授权，仅撤销本工具创建且策略未变化的规则。',
          _ => '',
        };
        if (!await confirm(actions[action] ?? action, details) || !mounted) {
          return;
        }
      }
      var result = await widget.model.diagnosticAction('doctorFix', {
        'action': action,
        'confirmed': action != 'close_processes',
      });
      // Server issues a single-use token for the exact displayed process list,
      // then a separate token for force termination only after normal close times out.
      for (var stage = 0; stage < 2 && mounted; stage++) {
        final receipt = result?['doctorFix'] as Map<String, dynamic>?;
        final id = receipt?['confirmationId'];
        if (id == null) break;
        if (!await confirm(
              stage == 0 ? '关闭这些游戏进程？' : '再次确认：强制结束？',
              '${receipt!['message']}',
            ) ||
            !mounted) {
          return;
        }
        result = await widget.model.diagnosticAction('doctorFix', {
          'action': action,
          'confirmed': true,
          'confirmationId': id,
        });
      }
      if (mounted) {
        setState(
          () => feedback =
              '${result?['doctorFix']?['message'] ?? widget.model.diagnosticError}',
        );
      }
    } catch (error) {
      if (mounted) {
        setState(
          () => feedback = error is PlatformException
              ? error.message ?? '系统操作未完成。'
              : '操作未完成，请重试。',
        );
      }
    } finally {
      if (mounted) setState(() => working = false);
    }
  }

  Future<void> export() async {
    final path = await channel.invokeMethod<String>('saveDiagnosticBundle', {
      'fileName':
          'PurpleMagic-Doctor-${DateTime.now().millisecondsSinceEpoch}.zip',
    });
    if (path == null || path.isEmpty || !mounted) return;
    final result = await widget.model.diagnosticAction('doctorExportBundle', {
      'path': path,
    });
    if (mounted && result?['diagnosticExport'] is Map) {
      setState(() {
        exported = result!['diagnosticExport']['path'] as String;
        feedback = '诊断包已保存，可交给管理员排查。';
      });
    }
  }

  Widget card(Map<String, dynamic> item, bool busy) {
    final status = item['status'];
    final color = switch (status) {
      'error' => const Color(0xffffb4ab),
      'warning' => const Color(0xffe3cfa9),
      'info' => const Color(0xff9fc5e8),
      'passed' => const Color(0xff9ac9b2),
      _ => const Color(0xffb3aebf),
    };
    final label = switch (status) {
      'error' => '需处理',
      'warning' => '请留意',
      'info' => '说明',
      'passed' => '已通过',
      _ => '无法检查 · 跳过',
    };
    return Container(
      key: ValueKey('doctor-card-${item['id']}'),
      margin: const EdgeInsets.only(bottom: 10),
      padding: const EdgeInsets.all(14),
      decoration: BoxDecoration(
        color: color.withValues(alpha: .06),
        border: Border.all(color: color.withValues(alpha: .25)),
        borderRadius: BorderRadius.circular(12),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              Icon(
                status == 'error'
                    ? Icons.error_outline
                    : status == 'passed'
                    ? Icons.check_circle_outline
                    : Icons.info_outline,
                size: 18,
                color: color,
              ),
              const SizedBox(width: 8),
              Expanded(
                child: Text(
                  '${item['title']}',
                  style: const TextStyle(fontWeight: FontWeight.w600),
                ),
              ),
              Text(label, style: TextStyle(color: color, fontSize: 11)),
            ],
          ),
          const SizedBox(height: 8),
          SelectableText(
            '${item['message']}',
            style: const TextStyle(fontSize: 12, height: 1.6),
          ),
          if ((item['actions'] as List? ?? []).isNotEmpty)
            Wrap(
              spacing: 8,
              children: [
                for (final action in (item['actions'] as List).cast<String>())
                  TextButton(
                    key: ValueKey('doctor-action-$action-${item['id']}'),
                    onPressed: busy ? null : () => act(action),
                    child: Text(
                      actions[action] ?? action,
                      style: const TextStyle(fontSize: 12),
                    ),
                  ),
              ],
            ),
        ],
      ),
    );
  }

  @override
  Widget build(BuildContext context) => AnimatedBuilder(
    animation: widget.model,
    builder: (context, _) {
      final model = widget.model;
      final report = model.doctor;
      final cards = (report['cards'] as List? ?? [])
          .cast<Map<String, dynamic>>()
          .toList();
      final originalOrder = {
        for (var i = 0; i < cards.length; i++) cards[i]['id']: i,
      };
      int rank(Object? value) => switch (value) {
        'error' => 0,
        'warning' => 1,
        'skipped' => 2,
        'info' => 3,
        _ => 4,
      };
      cards.sort((a, b) {
        final order = rank(a['status']).compareTo(rank(b['status']));
        return order != 0
            ? order
            : originalOrder[a['id']]!.compareTo(originalOrder[b['id']]!);
      });
      final running = report['running'] == true;
      final busy = working || model.diagnosticBusy || running || model.busy;
      final issues = cards.where((c) => c['status'] == 'error').length;
      final passed = cards.where((c) => c['status'] == 'passed').toList();
      return ConstrainedBox(
        constraints: BoxConstraints(
          maxHeight: MediaQuery.sizeOf(context).height - 64,
        ),
        child: Padding(
          padding: const EdgeInsets.all(24),
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Row(
                children: [
                  const Icon(
                    Icons.health_and_safety_outlined,
                    color: Color(0xffe3cfa9),
                  ),
                  const SizedBox(width: 10),
                  const Expanded(
                    child: Text('错误诊断与日志中心', style: TextStyle(fontSize: 21)),
                  ),
                  IconButton(
                    tooltip: '关闭诊断面板',
                    onPressed: () => Navigator.pop(context),
                    icon: const Icon(Icons.close),
                  ),
                ],
              ),
              Text(
                running
                    ? '正在检查 · ${cards.length}/12'
                    : cards.isEmpty
                    ? '运行体检，查看启动与连接问题'
                    : issues > 0
                    ? '发现 $issues 项需处理问题'
                    : '体检完成，请查看提示与跳过项目',
                key: const Key('doctor-summary'),
                style: const TextStyle(color: Color(0xffe3cfa9), height: 1.8),
              ),
              Wrap(
                spacing: 8,
                children: [
                  TextButton.icon(
                    key: const Key('doctor-recheck'),
                    onPressed: busy ? null : run,
                    icon: const Icon(Icons.refresh, size: 18),
                    label: const Text('重新检测'),
                  ),
                  TextButton.icon(
                    key: const Key('doctor-copy'),
                    onPressed: running || report.isEmpty
                        ? null
                        : () async {
                            await Clipboard.setData(
                              ClipboardData(text: '${report['summary'] ?? ''}'),
                            );
                            if (mounted) setState(() => feedback = '摘要已复制。');
                          },
                    icon: const Icon(Icons.copy, size: 17),
                    label: const Text('复制摘要'),
                  ),
                  TextButton.icon(
                    key: const Key('doctor-export'),
                    onPressed: busy || report.isEmpty
                        ? null
                        : () => act('export_bundle'),
                    icon: const Icon(Icons.save_alt, size: 18),
                    label: const Text('导出诊断包'),
                  ),
                ],
              ),
              if (!confirming && (running || working || model.diagnosticBusy))
                const LinearProgressIndicator(minHeight: 2),
              if (feedback.isNotEmpty || model.diagnosticError.isNotEmpty)
                Padding(
                  padding: const EdgeInsets.symmetric(vertical: 8),
                  child: SelectableText(
                    '$feedback ${model.diagnosticError}'.trim(),
                    key: const Key('doctor-feedback'),
                    style: const TextStyle(fontSize: 12),
                  ),
                ),
              if (exported.isNotEmpty)
                TextButton(
                  onPressed: () async {
                    try {
                      await channel.invokeMethod<void>('revealInExplorer', {
                        'path': exported,
                      });
                    } catch (_) {
                      if (mounted) {
                        setState(() => feedback = '诊断包定位失败，请检查保存位置。');
                      }
                    }
                  },
                  child: const Text('在文件夹中查看诊断包'),
                ),
              const SizedBox(height: 8),
              Flexible(
                child: SingleChildScrollView(
                  key: const Key('doctor-scroll'),
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.stretch,
                    children: [
                      for (final item in cards.where(
                        (c) => c['status'] != 'passed',
                      ))
                        card(item, busy),
                      if (passed.isNotEmpty)
                        ExpansionTile(
                          key: const Key('doctor-passed'),
                          title: Text('已通过 ${passed.length} 项'),
                          children: [
                            for (final item in passed) card(item, busy),
                          ],
                        ),
                      ExpansionTile(
                        key: const Key('doctor-advanced'),
                        title: const Text('高级排查 · 日志与闪退抓栈'),
                        subtitle: const Text(
                          '查看最近五次日志；深度抓栈需另行开启',
                          style: TextStyle(fontSize: 11),
                        ),
                        children: [
                          SizedBox(
                            height: 420,
                            child: DiagnosticsPanel(model: model),
                          ),
                          SwitchListTile(
                            key: const Key('doctor-deep-capture'),
                            title: const Text('后续启动启用闪退深度抓栈'),
                            subtitle: const Text(
                              '默认关闭 · 可能请求 UAC；已运行游戏可使用上方会话权限按钮',
                              style: TextStyle(fontSize: 11),
                            ),
                            value: model.attachCrashDebugger,
                            onChanged: busy ? null : deepCapture,
                          ),
                        ],
                      ),
                    ],
                  ),
                ),
              ),
            ],
          ),
        ),
      );
    },
  );
}
