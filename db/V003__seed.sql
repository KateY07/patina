-- Patina · 存储架构契约 v1.9 · V003 预置数据
-- 执行账号：管理员
-- 属性设置按契约 6.2 的完整形式书写（默认值已补齐）。

SET time_zone = '+00:00';
USE tldb;

-- 用户：1 = system（预置数据的作者，不能登录，不出现在用户管理中）；2 = test（系统管理员，密码见 README.md）
INSERT INTO app_user (id, username, display_name, password_hash, role, is_active) VALUES
  (1, 'system', '系统',     NULL, 'admin', 1),
  (2, 'test',   '测试用户', 'pbkdf2_sha256$600000$XgtcX/1C+fKW7ep3fxY/hA==$taHqBAi1qNQN6Pi+31nr+Gem9xVAHgvV/MdQeC/qNFc=', 'admin', 1);

-- 属性字典：只预置基本属性（不可停用）。其他属性由用户按需新增
INSERT INTO attribute_def (attr_key, label, type, settings, sort_order, is_system, created_by, updated_by) VALUES
('name',        '名称', 'text',     '{"max_length":100}', 10, 1, 1, 1),
('tags',        '标签', 'tags',     '{}',                 20, 1, 1, 1),
('remark',      '备注', 'textarea', '{"max_length":500}', 30, 1, 1, 1),
('attachments', '附件', 'files',    '{}',                 40, 1, 1, 1);

-- 标签字典：常用的状态和位置。其他标签（型号、客户等）在录入时自动新建
INSERT INTO tag (name, group_name, color, description, created_by, updated_by) VALUES
('已售出', '状态', '#188038', '已卖给客户',                 1, 1),
('已借出', '状态', '#1e6fd9', '借给客户或内部使用，需要归还', 1, 1),
('客诉中', '状态', '#d93025', '有未解决的客户投诉',           1, 1),
('需关注', '状态', '#e37400', '有异常，需要跟进',             1, 1),
('一号仓', '位置', '#7c3aed', NULL,                           1, 1),
('二号仓', '位置', '#7c3aed', NULL,                           1, 1),
('维修间', '位置', '#7c3aed', NULL,                           1, 1),
('客户处', '位置', '#7c3aed', '已交付到客户手中',             1, 1);
