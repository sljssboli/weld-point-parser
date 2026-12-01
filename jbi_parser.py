import os
import re

# 匹配安川JBI调用格式 CALL JOB:XXXX 和 CALL "XXXX"
RE_CALL = re.compile(
    r'\bCALL\s+(?:JOB:)?(?:"([^"]+)"|\'([^\']+)\'|([^\s]+))',
    re.IGNORECASE
)
RE_SWITCH = re.compile(
    r'^\s*SWITCH\s+(\S+)(?:\s+CASE\s+(\S+))?',
    re.IGNORECASE
)
RE_CASE = re.compile(r'^\s*CASE\s+(\S+)', re.IGNORECASE)
RE_BRANCH_END = re.compile(r'^\s*(?:DEFAULT|ENDSWITCH)\b', re.IGNORECASE)
# 匹配安川机器人焊点指令
RE_SPOT = re.compile(r'^\s*SVSPOTMOV\b', re.IGNORECASE)
# 注释行：单引号开头
RE_COMMENT = re.compile(r'^\s*\'')
# 禁用/注释指令以 COMM 开头
RE_DISABLED = re.compile(r'^\s*COMM(?:\s|$)', re.IGNORECASE)


class JbiParser:
    def __init__(self):
        self.visited = set()  # 防循环调用死循环
        self.spot_collect = []

    def reset(self):
        self.visited.clear()
        self.spot_collect.clear()

    def read_jbi_lines(self, file_path):
        """读取JBI，安川文件编码GBK，跳过注释空行"""
        lines = []
        try:
            with open(file_path, "r", encoding="gbk") as f:
                raw = f.readlines()
        except UnicodeDecodeError:
            with open(file_path, "r", encoding="utf-8", errors="ignore") as f:
                raw = f.readlines()

        for line in raw:
            line_strip = line.strip()
            if not line_strip:
                continue
            if RE_COMMENT.match(line_strip) or RE_DISABLED.match(line_strip):
                continue
            lines.append(line_strip)
        return lines

    def extract_call(self, lines):
        """提取当前文件所有 CALL 的子程序名（大写统一）"""
        call_list = []
        for line in lines:
            m = RE_CALL.search(line)
            if m:
                sub_name = next(group for group in m.groups() if group).upper()
                if not sub_name.endswith(".JBI"):
                    sub_name += ".JBI"
                call_list.append(sub_name)
        return list(set(call_list))

    def extract_calls_with_case(self, lines):
        """提取有效CALL，并记录其所属SWITCH变量和CASE编号。"""
        calls = []
        switch_var = None
        case_value = None
        for line in lines:
            switch_match = RE_SWITCH.match(line)
            if switch_match:
                switch_var = switch_match.group(1)
                case_value = switch_match.group(2)
                continue

            case_match = RE_CASE.match(line)
            if case_match:
                case_value = case_match.group(1)
                continue

            if RE_BRANCH_END.match(line):
                case_value = None
                continue

            call_match = RE_CALL.search(line)
            if call_match:
                job_name = next(group for group in call_match.groups() if group)
                if not job_name.upper().endswith(".JBI"):
                    job_name += ".JBI"
                calls.append({
                    "name": job_name,
                    "switch": switch_var,
                    "case": case_value
                })
        return calls

    def count_spot(self, lines):
        cnt = 0
        for line in lines:
            if RE_SPOT.match(line):
                cnt += 1
        return cnt

    def recursive_parse_jbi(self, jbi_file, base_dir, parent):
        """
        递归解析调用链
        :param jbi_file: 当前jbi完整路径
        :param base_dir: 工位目录
        :param parent: 父程序名
        :return: call_tree(list), spot_result(list)
        """
        self.reset()
        call_tree = []

        def _dfs(current_jbi_name, p_name):
            current_full = os.path.join(base_dir, current_jbi_name)
            key = current_full.upper()
            if key in self.visited:
                return
            if not os.path.exists(current_full):
                print(f"⚠️ 文件不存在，跳过：{current_jbi_name}")
                return
            self.visited.add(key)

            lines = self.read_jbi_lines(current_full)
            spot_cnt = self.count_spot(lines)
            self.spot_collect.append({
                "name": current_jbi_name,
                "parent": p_name,
                "count": spot_cnt,
                "fullpath": current_full
            })
            call_subs = self.extract_call(lines)
            for sub in call_subs:
                call_tree.append(sub)
                _dfs(sub, current_jbi_name)

        start_name = os.path.basename(jbi_file).upper()
        _dfs(start_name, parent)
        return call_tree, self.spot_collect
