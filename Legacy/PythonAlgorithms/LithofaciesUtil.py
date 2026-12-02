"""岩相识别算法。

用途：根据测井或储层特征识别岩相类别。
类型：储层表征 / 多分类。
核心模型：PyTorch CNN 与 XGBoost，对比后保存较优模型。
输出：岩相分类结果。
"""

import os
import uuid
import random
from typing import Dict, Any

import joblib
import numpy as np
import pandas as pd
from sklearn.metrics import accuracy_score 
import torch
from torch import nn
from torch.utils.data import DataLoader, TensorDataset
from sklearn.model_selection import train_test_split
from xgboost import XGBClassifier
from sklearn.preprocessing import StandardScaler
from scipy.stats import randint, uniform, dirichlet
from sklearn.neighbors import NearestNeighbors
from imblearn.over_sampling import SMOTE
from sklearn.model_selection import RandomizedSearchCV
from .support import AlgorithmsTypeEnum, DepthToRange, KldException, Model, ModelService, TextToNumber, get_config, kld, sse_manager


def one_hot_encode(labels, num_classes):
    labels = np.asarray(labels, dtype=int).reshape(-1)
    result = np.zeros((labels.shape[0], num_classes), dtype=np.float32)
    result[np.arange(labels.shape[0]), labels] = 1.0
    return result


class TorchCNNNetwork(nn.Module):
    def __init__(self, n_features, n_classes, conv_filters, dense_units):
        super().__init__()
        kernel_size = 3 if n_features >= 4 else 1
        padding = 1 if kernel_size == 3 else 0
        self.features = nn.Sequential(
            nn.Conv1d(1, int(conv_filters), kernel_size=kernel_size, padding=padding),
            nn.ReLU(),
            nn.MaxPool1d(kernel_size=2),
            nn.Flatten(),
        )
        pooled_features = max(1, n_features // 2) * int(conv_filters)
        self.classifier = nn.Sequential(
            nn.Linear(pooled_features, int(dense_units)),
            nn.ReLU(),
            nn.Linear(int(dense_units), int(n_classes)),
        )

    def forward(self, x):
        if x.ndim == 3:
            x = x.transpose(1, 2)
        else:
            x = x.unsqueeze(1)
        return self.classifier(self.features(x))


class TorchCNNClassifier:
    def __init__(self, n_features, n_classes, conv_filters, dense_units, learning_rate):
        self.n_features = int(n_features)
        self.n_classes = int(n_classes)
        self.conv_filters = int(conv_filters)
        self.dense_units = int(dense_units)
        self.learning_rate = float(learning_rate)
        self.device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
        self.model = TorchCNNNetwork(
            self.n_features,
            self.n_classes,
            self.conv_filters,
            self.dense_units,
        ).to(self.device)

    def fit(self, x_train, y_train, epochs=10, batch_size=32, validation_data=None, verbose=0):
        x_tensor = torch.as_tensor(x_train, dtype=torch.float32)
        y_tensor = torch.as_tensor(np.argmax(y_train, axis=1), dtype=torch.long)
        loader = DataLoader(TensorDataset(x_tensor, y_tensor), batch_size=int(batch_size), shuffle=True)
        criterion = nn.CrossEntropyLoss()
        optimizer = torch.optim.Adam(self.model.parameters(), lr=self.learning_rate)

        history = {"val_accuracy": []}
        for _ in range(int(epochs)):
            self.model.train()
            for batch_x, batch_y in loader:
                batch_x = batch_x.to(self.device)
                batch_y = batch_y.to(self.device)
                optimizer.zero_grad()
                loss = criterion(self.model(batch_x), batch_y)
                loss.backward()
                optimizer.step()

            if validation_data is not None:
                val_x, val_y = validation_data
                val_pred = self.predict(val_x)
                val_true = np.argmax(val_y, axis=1)
                history["val_accuracy"].append(float(accuracy_score(val_true, val_pred)))

        if not history["val_accuracy"]:
            train_pred = self.predict(x_train)
            history["val_accuracy"].append(float(accuracy_score(y_tensor.numpy(), train_pred)))

        return type("TorchHistory", (), {"history": history})()

    def predict(self, x_data):
        self.model.eval()
        x_tensor = torch.as_tensor(x_data, dtype=torch.float32).to(self.device)
        with torch.no_grad():
            logits = self.model(x_tensor)
            return torch.argmax(logits, dim=1).cpu().numpy()

class RWDLS:
    def __init__(self, k_neighbors=5, n_shadow=2, b_points=3,
                 target_min_count=100, small_threshold=10,
                 random_state=42):
        self.k = k_neighbors
        self.n_shadow = n_shadow
        self.b_points = b_points
        self.target_min_count = target_min_count
        self.small_threshold = small_threshold
        self.random_state = random_state
        np.random.seed(random_state)

    def _relative_density(self, X):
        """基于逆距离的相对密度"""
        n_neighbors = min(self.k + 1, len(X))
        if n_neighbors <= 1:
            return np.ones(len(X)) / len(X)
        nbrs = NearestNeighbors(n_neighbors=n_neighbors).fit(X)
        distances, _ = nbrs.kneighbors(X)
        distances = distances[:, 1:]
        inv = 1.0 / (distances + 1e-8)
        local_density = np.sum(inv, axis=1)
        return local_density / np.sum(local_density)

    def _generate_shadow_samples(self, X):
        """影子样本：高斯扰动"""
        shadows = []
        for x in X:
            stds = np.std(X, axis=0, ddof=1)
            for _ in range(self.n_shadow):
                noise = np.random.normal(0, 0.1, size=X.shape[1]) * (stds + 1e-8)
                shadows.append(x + noise)
        return np.array(shadows)

    def _generate_new_samples(self, candidate_pool, n_samples, X_all, y_all, cls):
        """凸组合 + 邻域一致性检查"""
        synthetic_samples = []
        max_trials = n_samples * 10  # 避免死循环
        trials = 0
        while len(synthetic_samples) < n_samples and trials < max_trials:
            trials += 1
            b = min(self.b_points, len(candidate_pool))
            idx = np.random.choice(len(candidate_pool), size=b, replace=(b < self.b_points))
            points = candidate_pool[idx]
            alpha = dirichlet([1] * b).rvs()[0]
            v = np.dot(alpha, points)

            # 全量邻域一致性检查
            k_neighbors = min(self.k, len(X_all) - 1)
            if k_neighbors < 1:
                synthetic_samples.append(v)
                continue
            nbrs_all = NearestNeighbors(n_neighbors=k_neighbors).fit(X_all)
            _, idx_all = nbrs_all.kneighbors([v])
            neighbor_labels = y_all[idx_all[0]]
            if np.mean(neighbor_labels == cls) >= 0.5:
                synthetic_samples.append(v)
        return np.array(synthetic_samples)

    def fit_resample(self, X, y):
        X = np.asarray(X)
        y = np.asarray(y)

        classes, counts = np.unique(y, return_counts=True)
        X_resampled, y_resampled = [X], [y]

        for cls, count in zip(classes, counts):
            if count == 1:  # 如果类别的样本数为 1，则跳过扩充
                print(f"类别 {cls} 的样本数为 1，跳过扩充。")
                continue

            if count < self.target_min_count:
                n_to_sample = self.target_min_count - count
                X_class = X[y == cls]

                # Step0: 极小类预扩充
                if len(X_class) < self.small_threshold:
                    n_needed = self.small_threshold - len(X_class)
                    stds = np.std(X_class, axis=0, ddof=1)
                    noise = np.random.normal(0, 0.05, size=(n_needed, X_class.shape[1])) * (stds + 1e-8)
                    extra = X_class[np.random.choice(len(X_class), n_needed, replace=True)] + noise
                    X_class = np.vstack([X_class, extra])

                # Step1: 相对密度筛选
                rd = self._relative_density(X_class)
                X_filtered = X_class[rd >= np.median(rd)]

                # Step2: 影子样本
                shadow_samples = self._generate_shadow_samples(X_filtered)

                # Step3: 候选池
                candidate_pool = np.vstack([X_filtered, shadow_samples])

                # Step4: 新样本生成（带邻域检查）
                new_samples = self._generate_new_samples(candidate_pool, n_to_sample, X, y, cls)

                if len(new_samples) > 0:
                    X_resampled.append(new_samples)
                    y_resampled.append(np.array([cls] * len(new_samples)))

        return np.vstack(X_resampled), np.hstack(y_resampled)


class Lithofacies(object):
    def __init__(self, user_id):
        self.user_id = user_id
        self.x_scaler_suffix = '_x_scaler'
        self.y_scaler_suffix = '_y_scaler'
        self.target_count = 100
        self.model_type=AlgorithmsTypeEnum.Lithofacies

    # 重采样函数，使用RWDLS
    def __sample_replenishment__(self, data):
        x = data.iloc[:, :-1].values
        y = data.iloc[:, -1].values
        rwdls = RWDLS(target_min_count=self.target_count)
        x_resampled, y_resampled = rwdls.fit_resample(x, y)
        resampled_df = pd.DataFrame(np.concatenate([x_resampled, y_resampled.reshape(-1, 1)], axis=1))
        resampled_df.columns = data.columns
        return resampled_df

        # CNN模型构建

    def build_cnn_model(self, x_train, y_train, conv_filters, dense_units, learning_rate):
        return TorchCNNClassifier(
            n_features=x_train.shape[1],
            n_classes=y_train.shape[1],
            conv_filters=conv_filters,
            dense_units=dense_units,
            learning_rate=learning_rate,
        )

        # 遗传算法优化CNN的超参数

    def genetic_algorithm_optimize(self, x_train, y_train, x_validation, y_validation):
        n_samples, n_features, _ = x_train.shape
        n_classes = y_train.shape[1]

        # 超参数区间设定
        if n_samples < 1000:
            conv_min, conv_max = 32, 128
            dense_min, dense_max = 64, 256
        elif n_samples < 5000:
            conv_min, conv_max = 32, 256
            dense_min, dense_max = 64, 512
        else:
            conv_min, conv_max = 32, 384
            dense_min, dense_max = 64, 768

        # 多类别任务扩大区间
        if n_classes > 5:
            conv_max *= 1.5
            dense_max *= 1.5

        lr_min, lr_max = 0.0001, 0.01

        # ------------------- population_size 和 generations  -------------------
        if n_samples < 1000:
            population_size = 6
            generations = 5
        elif n_samples < 5000:
            population_size = 8
            generations = 8
        else:
            population_size = 12
            generations = 12

        print(
            f"连续区间: conv_filters={conv_min}-{conv_max}, dense_units={dense_min}-{dense_max}, learning_rate={lr_min}-{lr_max}")
        print(f"population_size={population_size}, generations={generations}")

        # 初始化种群
        population = []
        for _ in range(population_size):
            individual = [
                random.randint(conv_min, conv_max),
                random.randint(dense_min, dense_max),
                random.uniform(lr_min, lr_max)
            ]
            population.append(individual)

        # 适应度函数
        def fitness(individual):
            conv_filters, dense_units, lr = individual
            model = self.build_cnn_model(x_train, y_train, conv_filters, dense_units, lr)
            history = model.fit(
                x_train, y_train, epochs=10, batch_size=32,
                validation_data=(x_validation, y_validation), verbose=0
            )
            return history.history['val_accuracy'][-1]

        # 遗传算法主循环
        for gen in range(generations):
            fitness_scores = [fitness(ind) for ind in population]
            sorted_pop = [x for _, x in sorted(zip(fitness_scores, population), key=lambda x: x[0], reverse=True)]
            population = sorted_pop[:len(sorted_pop) // 2]

            # 交叉和变异生成新个体
            new_population = population.copy()
            while len(new_population) < population_size:
                parent1, parent2 = random.sample(population, 2)
                child = [
                    random.choice([parent1[0], parent2[0]]),
                    random.choice([parent1[1], parent2[1]]),
                    random.choice([parent1[2], parent2[2]])
                ]
                if random.random() < 0.3:
                    child[0] = random.randint(conv_min, conv_max)
                if random.random() < 0.3:
                    child[1] = random.randint(dense_min, dense_max)
                if random.random() < 0.3:
                    child[2] = random.uniform(lr_min, lr_max)
                new_population.append(child)
            population = new_population

        # 返回最优个体
        final_fitness = [fitness(ind) for ind in population]
        best_idx = np.argmax(final_fitness)
        best_params = population[best_idx]
        return best_params

        # XGBoost模型训练和评估

    def train_and_predict_xgb(self, X_train, y_train, X_test, y_test):
        # 使用训练集和测试集
        xgb = XGBClassifier(random_state=42, eval_metric='mlogloss')

        # 定义参数范围
        param_distributions = self.get_param_distributions(X_train.shape[0], X_train.shape[1], len(np.unique(y_train)))

        random_search = RandomizedSearchCV(
            estimator=xgb,
            param_distributions=param_distributions,
            n_iter=100,  # 随机采样100组参数
            cv=3,
            scoring='accuracy',
            n_jobs=-1,
            random_state=42,
            verbose=1
        )

        random_search.fit(X_train, y_train)

        print("\n最佳参数:", random_search.best_params_)

        best_model = random_search.best_estimator_

        # 预测
        y_pred = best_model.predict(X_test)

        # 如果 y_test 是独热编码格式，需要将其转换为类别标签
        y_test_labels = np.argmax(y_test, axis=1)
        accuracy = accuracy_score(y_test_labels, y_pred)

        return best_model, accuracy

        # 动态设置XGBoost的参数范围

    def get_param_distributions(self, n_samples, n_features, n_classes):
        print(f"\n数据规模: {n_samples} 样本, {n_features} 特征, {n_classes} 类别")

        # 样本量档位
        if n_samples < 1000:
            n_estimators_range = randint(50, 100)
            max_depth_range = randint(3, 7)
        elif n_samples <= 5000:
            n_estimators_range = randint(50, 80)
            max_depth_range = randint(3, 6)
        else:
            n_estimators_range = randint(50, 70)
            max_depth_range = randint(3, 5)

        # 连续参数区间
        learning_rate_range = uniform(0.01, 0.3)  # 0.01~0.31
        subsample_range = uniform(0.6, 0.4)  # 0.6~1.0
        colsample_bytree_range = uniform(0.6, 0.4)  # 0.6~1.0

        # 多类别任务时可适当扩大 n_estimators
        if n_classes > 5:
            n_estimators_range = randint(n_estimators_range.a, n_estimators_range.b * 2)

        return {
            'n_estimators': n_estimators_range,
            'max_depth': max_depth_range,
            'learning_rate': learning_rate_range,
            'subsample': subsample_range,
            'colsample_bytree': colsample_bytree_range
        }

        # 训练主程序

    def train(self, model:Model,model_logging_infos,train_list):
        self.model_name = f'{self.user_id}_LF_{uuid.uuid4()}'
        self.x_scaler_name = f'{self.model_name}{self.x_scaler_suffix}'
        self.y_scaler_name = f'{self.model_name}{self.y_scaler_suffix}'
        self.model=model
        self.model_logging_infos = model_logging_infos
        # 数据准备
        x_all = train_list.iloc[:, :-1].values
        y_all = train_list.iloc[:, -1].values
        unique_classes = np.unique(y_all)
        num_classes = len(unique_classes)

        textToNumber = TextToNumber()
        # 用所有类型生成模型
        textToNumber.convert(unique_classes, self.y_scaler_name)
        y_all = textToNumber.convert(y_all, self.y_scaler_name)

        y_all_result = one_hot_encode(y_all, num_classes=num_classes)

        x_scaler = StandardScaler()
        x_all_scaled = x_scaler.fit_transform(x_all)

        # 这里重新将数据转换为三维形状
        x_all_result = x_all_scaled.reshape(x_all_scaled.shape[0], x_all_scaled.shape[1], 1)

        # 划分训练集和测试集 (80% 训练集, 20% 测试集)
        x_train_result, x_test_result, y_train_result, y_test_result = train_test_split(
            x_all_result, y_all_result, test_size=0.2, random_state=42
        )

        # 测试集标准化：使用训练集的标准化器对测试集进行标准化处理
        x_test_scaled = x_test_result  # 使用训练集的标准化器

        # 在划分训练集和测试集之后对训练集进行重采样
        print("对训练集进行SMOTE重采样...")
        train_data = pd.DataFrame(np.concatenate((x_train_result.reshape(x_train_result.shape[0], -1),
                                                  np.argmax(y_train_result, axis=1).reshape(-1, 1)), axis=1))
        train_data.columns = list(train_list.columns[:-1]) + [train_list.columns[-1]]  # 添加标签列名

        # 重采样：只对训练集进行重采样
        resampled_df = self.__sample_replenishment__(train_data)

        # 处理扩充后的训练数据
        x_resampled = resampled_df.iloc[:, :-1].values
        y_resampled = resampled_df.iloc[:, -1].values
        y_resampled_result = one_hot_encode(y_resampled, num_classes=num_classes)

        # 重采样后数据标准化
        x_resampled_scaled = x_resampled # 先转换为二维
        x_resampled_result = x_resampled_scaled.reshape(x_resampled_scaled.shape[0], x_resampled_scaled.shape[1], 1)

        # 遗传算法优化CNN超参数
        best_conv_filters, best_dense_units, best_lr = self.genetic_algorithm_optimize(
            x_resampled_result, y_resampled_result, x_test_scaled, y_test_result
        )

        # 使用最优参数训练CNN
        cnn_model = self.build_cnn_model(x_resampled_result, y_resampled_result, best_conv_filters, best_dense_units,
                                         best_lr)
        # 将验证集从二维 reshape 为三维（与训练集形状一致）
        x_test_reshaped = x_test_scaled.reshape(x_test_scaled.shape[0], x_test_scaled.shape[1], 1)
        cnn_model.fit(x_resampled_result, y_resampled_result, epochs=300, batch_size=32,
                      validation_data=(x_test_reshaped, y_test_result))
        # 评估CNN
        y_test_pred_classes_cnn = cnn_model.predict(x_test_scaled)  # 使用标准化后的测试集
        cnn_accuracy = accuracy_score(np.argmax(y_test_result, axis=1), y_test_pred_classes_cnn)

        # 在 train 方法中，创建二维测试集
        x_test_for_xgb = x_test_result.reshape(x_test_result.shape[0], -1)  # (n_samples, n_features)

        # 训练 XGBoost 模型
        xgb_model, xgb_accuracy = self.train_and_predict_xgb(
            x_resampled_scaled, y_resampled,
            x_test_for_xgb, y_test_result  # 使用二维数据
        )
        print(f"CNN 准确率: {cnn_accuracy}")
        print(f"XGBoost 准确率: {xgb_accuracy}")

        # 比较模型
        if cnn_accuracy >= xgb_accuracy:
            best_model = cnn_model
            accuracy_result = cnn_accuracy
        else:
            best_model = xgb_model
            accuracy_result = xgb_accuracy

        cfg=get_config()

        joblib.dump(x_scaler,os.path.join(cfg.model.path, self.x_scaler_name))
        # 保存最优模型
        joblib.dump(best_model, os.path.join(cfg.model.path, self.model_name))

        print(f"Best Model: {best_model}")
        print(f"Accuracy: {accuracy_result}")

        self.model.score = accuracy_result
        self.model.model_code = self.model_name
        self.model.evaluation_metric="accuracy"
        model_id = ModelService.create(self.model, self.model_logging_infos)

        model_result: Dict[str, Any] = {
            "model_id": model_id,
            "model_name": self.model.model_name,
            "evaluation_metric": "accuracy",
            "score": accuracy_result,
            'model_type': self.model_type
        }

        sse_manager.send_to_user_sync(self.user_id, model_result, "model_train_result")

        return self.model_name, accuracy_result

    def predict(self, model_id, df):
        model_entity = ModelService.query_by_id(model_id)

        if model_entity is None:
            e = KldException("模型对象不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound.value)
            raise e
        # model_entity.model_code
        self.model_name = model_entity.model_code
        self.x_scaler_name = f'{self.model_name}{self.x_scaler_suffix}'
        self.y_scaler_name = f'{self.model_name}{self.y_scaler_suffix}'

        cfg=get_config()

        model_path = os.path.join(cfg.model.path, self.model_name)
        if not os.path.exists(model_path):
            e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e
        x_scaler_id = f'{cfg.model.path}/{self.x_scaler_name}'
        if not os.path.exists(x_scaler_id):
            e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e

        y_scaler_id = f'{cfg.model.path}/{self.y_scaler_name}'
        if not os.path.exists(y_scaler_id):
            e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e

        x_scaler_fit = joblib.load(x_scaler_id)
        y_scaler_fit = joblib.load(y_scaler_id)
        # x_train_scaled = x_scaler_fit.transform(df.iloc[:, 1:])
        x_train_result = x_scaler_fit.transform(df.iloc[:, :].values.reshape(df.iloc[:, :].shape[0], -1))  # 使用训练集的标准化器
        model = joblib.load(model_path)
        y_train_pred = model.predict(x_train_result)

        y_result = y_scaler_fit.inverse_transform(y_train_pred)
        df_result = pd.concat([df.iloc[:, 0].reset_index(drop=True), pd.DataFrame(y_result, columns=[model_entity.target_logging])], axis=1)
        # df_result.columns=['depth',model_entity.target_logging]
        # depthToRange=DepthToRange('depth')
        # depthToRangeResult=depthToRange.convert(df_result)
        return df_result
